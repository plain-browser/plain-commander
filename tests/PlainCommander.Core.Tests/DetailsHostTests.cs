using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using PlainCommander.Core.Details;
using PlainCommander.Core.ShellHost;
using Xunit;

namespace PlainCommander.Core.Tests;

public sealed class DetailsHostTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The limit while nothing is meant to hang: a slow build machine must not trip it.</summary>
    private static readonly TimeSpan Calm = TimeSpan.FromSeconds(30);

    /// <summary>The limit for the one request that is meant to hang.</summary>
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(2);

    static DetailsHostTests()
    {
        // These tests block threads of the pool (the clients wait for answers) while the fake host that answers them
        // also needs pool threads. A two-core build machine starts new ones slowly, and the limits of a hang case
        // then run out on requests that were fine: the real host is a process of its own and never competes.
        ThreadPool.SetMinThreads(64, 64);
    }

    private readonly FakeLauncher _launcher = new();
    private readonly DetailsHostClient _client;
    private DateTime _clock = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    public DetailsHostTests()
    {
        _client = new DetailsHostClient(_launcher, () => _clock) { ReadTimeout = Calm };
    }

    public void Dispose()
    {
        _client.Dispose();
        _launcher.ReleaseAll();
    }

    [Fact]
    public void Details_survive_the_pipe()
    {
        var taken = new DateTimeOffset(2026, 5, 17, 14, 30, 0, TimeSpan.FromHours(2));
        _launcher.Provider = path => new FileDetails(4032, 3024, taken, TimeSpan.FromSeconds(187), "1.2.3 zażółć");

        var details = _client.Read("C:\\photos\\a b ü.jpg");

        details.Should().Be(new FileDetails(4032, 3024, taken, TimeSpan.FromSeconds(187), "1.2.3 zażółć"));
        _launcher.Seen.Should().Equal("C:\\photos\\a b ü.jpg");
    }

    [Fact]
    public void A_file_with_nothing_known_reads_as_none()
    {
        _launcher.Provider = _ => FileDetails.None;

        _client.Read("C:\\a.txt").Should().Be(FileDetails.None);
    }

    [Fact]
    public void Many_threads_read_at_once_and_each_gets_its_own_answer()
    {
        _launcher.Provider = path => new FileDetails(Width: int.Parse(path[(path.LastIndexOf('\\') + 1)..path.LastIndexOf('.')], System.Globalization.CultureInfo.InvariantCulture));
        // A slow build machine can stall a thread for longer than the short limit the hang tests use: this one is about
        // answers reaching the right readers, not about time.
        using var client = new DetailsHostClient(_launcher) { ReadTimeout = TimeSpan.FromSeconds(60) };
        var wrong = new ConcurrentBag<int>();

        // As the app reads: a handful of worker threads (Parallel.ForEach with the panel's 8 readers).
        Parallel.ForEach(
            Enumerable.Range(1, 400),
            new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i =>
            {
                if (client.Read($"C:\\p\\{i}.jpg").Width != i)
                {
                    wrong.Add(i);
                }
            });

        wrong.Should().BeEmpty();
        client.Starts.Should().Be(1);
    }

    [Fact]
    public void A_provider_that_throws_gives_none_and_the_host_goes_on()
    {
        _launcher.Provider = path => path.Contains("bad", StringComparison.Ordinal) ? throw new InvalidOperationException("handler") : new FileDetails(Width: 1);

        _client.Read("C:\\bad.jpg").Should().Be(FileDetails.None);
        _client.Read("C:\\good.jpg").Width.Should().Be(1);
        _client.Starts.Should().Be(1);
    }

    [Fact]
    public void A_host_that_hangs_is_ended_and_that_file_is_not_asked_again()
    {
        var hang = new ManualResetEventSlim();
        _launcher.Provider = path => path.Contains("hang", StringComparison.Ordinal) ? Block(hang) : new FileDetails(Width: 7);

        var started = Stopwatch();
        _client.ReadTimeout = Short;
        _client.Read("C:\\hang.mkv").Should().Be(FileDetails.None);
        _client.ReadTimeout = Calm;
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        _launcher.Hosts[0].Killed.Should().BeTrue();

        _client.Read("C:\\fine.jpg").Width.Should().Be(7, "the next file gets a new host");
        _client.Starts.Should().Be(2);
        var starts = _client.Starts;
        _client.Read("C:\\hang.mkv").Should().Be(FileDetails.None);
        _client.Starts.Should().Be(starts, "the file that hung is not sent again");
        hang.Set();
    }

    [Fact]
    public async Task Files_read_beside_the_one_that_hung_are_asked_again_on_the_new_host()
    {
        var hang = new ManualResetEventSlim();
        _launcher.Provider = path => path.Contains("hang", StringComparison.Ordinal) ? Block(hang) : new FileDetails(Width: 9);

        _client.ReadTimeout = Short;
        var culprit = Task.Run(() => _client.Read("C:\\hang.mkv"));
        await Task.Delay(100, TestContext.Current.CancellationToken); // it is the oldest request
        var others = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => _client.Read($"C:\\o{i}.jpg"))));
        _client.ReadTimeout = Calm;

        (await culprit.WaitAsync(Patience, TestContext.Current.CancellationToken)).Should().Be(FileDetails.None);
        others.Should().OnlyContain(d => d.Width == 9);
        hang.Set();
    }

    [Fact]
    public void A_host_that_dies_gives_none_and_the_next_file_gets_a_new_one()
    {
        _launcher.Provider = path => path.Contains("crash", StringComparison.Ordinal) ? throw new FailFastException() : new FileDetails(Width: 3);

        _client.Read("C:\\crash.heic").Should().Be(FileDetails.None);
        _client.Read("C:\\ok.jpg").Width.Should().Be(3);
        _client.Starts.Should().Be(2);
    }

    [Fact]
    public void After_repeated_deaths_the_host_is_left_alone_for_a_while()
    {
        _launcher.Provider = _ => throw new FailFastException();

        for (var i = 0; i < 3; i++)
        {
            _client.Read($"C:\\crash{i}.heic").Should().Be(FileDetails.None);
        }

        _client.Starts.Should().Be(3);
        _launcher.Provider = _ => new FileDetails(Width: 1);
        _client.Read("C:\\fine.jpg").Should().Be(FileDetails.None, "three deaths within a minute: no more tries yet");
        _client.Starts.Should().Be(3);

        _clock += TimeSpan.FromMinutes(2);
        _client.Read("C:\\fine.jpg").Width.Should().Be(1);
        _client.Starts.Should().Be(4);
    }

    [Fact]
    public void A_host_that_does_not_start_gives_none()
    {
        _launcher.FailNextStart = true;

        _client.Read("C:\\a.jpg").Should().Be(FileDetails.None);
        _client.Read("C:\\a.jpg").Should().Be(FileDetails.None);
    }

    [Fact]
    public void After_the_client_is_closed_nothing_starts()
    {
        _client.Dispose();

        _client.Read("C:\\a.jpg").Should().Be(FileDetails.None);
        _launcher.Hosts.Should().BeEmpty();
    }

    [Fact]
    public void The_host_ends_when_the_app_closes_the_pipe()
    {
        _launcher.Provider = _ => new FileDetails(Width: 1);
        _client.Read("C:\\a.jpg");

        _client.Dispose();

        _launcher.Hosts[0].Stopped.Wait(Patience, TestContext.Current.CancellationToken).Should().BeTrue();
        _launcher.Hosts[0].Killed.Should().BeFalse();
    }

    private static System.Diagnostics.Stopwatch Stopwatch() => System.Diagnostics.Stopwatch.StartNew();

    private static FileDetails Block(ManualResetEventSlim release)
    {
        release.Wait(TimeSpan.FromSeconds(30));
        return FileDetails.None;
    }

    /// <summary>What a process that dies on the spot looks like to the host loop.</summary>
    private sealed class FailFastException : Exception;

    private sealed class FakeLauncher : IHostLauncher
    {
        public List<InProcessHost> Hosts { get; } = [];

        public Func<string, FileDetails> Provider { get; set; } = _ => FileDetails.None;

        public ConcurrentQueue<string> SeenPaths { get; } = new();

        public IReadOnlyList<string> Seen => [.. SeenPaths];

        public bool FailNextStart { get; set; }

        public IHostProcess Start()
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new IOException("No such program.");
            }

            var host = new InProcessHost(path =>
            {
                SeenPaths.Enqueue(path);
                return Provider(path);
            });
            Hosts.Add(host);
            return host;
        }

        public void ReleaseAll()
        {
            foreach (var host in Hosts)
            {
                host.Kill();
            }
        }
    }

    private sealed class InProcessHost : IHostProcess
    {
        private readonly TextWriter _hostOut;

        public InProcessHost(Func<string, FileDetails> provider)
        {
            var toHost = Channel.CreateUnbounded<string>();
            var fromHost = Channel.CreateUnbounded<string>();
            Input = new LineWriter(toHost.Writer);
            Output = new LineReader(fromHost.Reader);
            _hostOut = new LineWriter(fromHost.Writer);
            var server = new DetailsHostServer(new LineReader(toHost.Reader), _hostOut, new Scripted(provider, this));
            new Thread(() =>
            {
                try
                {
                    server.Run();
                }
                catch (FailFastException)
                {
                    // the process died: whatever it was answering is lost with it
                }
                finally
                {
                    _hostOut.Dispose();
                    Stopped.Set();
                }
            })
            { IsBackground = true, Name = "Fake details host" }.Start();
        }

        public int Id => 4242;

        public TextWriter Input { get; }

        public TextReader Output { get; }

        public bool Killed { get; private set; }

        public ManualResetEventSlim Stopped { get; } = new();

        public void Kill()
        {
            Killed = true;
            _hostOut.Dispose();
            Input.Dispose();
        }

        public void Dispose()
        {
        }

        /// <summary>A "crash" ends the host loop the way a dead process ends the real one: the pipe closes, nothing more is answered.</summary>
        private sealed class Scripted(Func<string, FileDetails> provider, InProcessHost host) : IFileDetailsProvider
        {
            public FileDetails Read(string path)
            {
                try
                {
                    return provider(path);
                }
                catch (FailFastException)
                {
                    host.Kill();
                    host.Killed = false; // it died by itself; nobody killed it
                    throw;
                }
            }
        }
    }

    private sealed class LineReader(ChannelReader<string> lines) : TextReader
    {
        public override string? ReadLine()
        {
            try
            {
                return lines.ReadAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public override async Task<string?> ReadLineAsync()
        {
            try
            {
                return await lines.ReadAsync();
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }

    private sealed class LineWriter(ChannelWriter<string> lines) : TextWriter
    {
        public override Encoding Encoding => HostLines.Utf8;

        public override void Write(char value) => throw new NotSupportedException("Whole lines only.");

        public override void WriteLine(string? value)
        {
            if (!lines.TryWrite(value ?? string.Empty))
            {
                throw new IOException("The pipe is closed.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lines.TryComplete();
            }

            base.Dispose(disposing);
        }
    }
}
