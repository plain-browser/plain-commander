using System.ComponentModel;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using PlainCommander.Core.ShellHost;
using Xunit;

namespace PlainCommander.Core.Tests;

public sealed class ShellActionsHostTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The limit while nothing is meant to hang: a slow build machine must not trip it.</summary>
    private static readonly TimeSpan Calm = TimeSpan.FromSeconds(30);

    static ShellActionsHostTests()
    {
        // These tests block threads of the pool (the clients wait for answers) while the fake host that answers them
        // also needs pool threads. A two-core build machine starts new ones slowly, and the limits of a hang case
        // then run out on requests that were fine: the real host is a process of its own and never competes.
        ThreadPool.SetMinThreads(64, 64);
    }

    private readonly FakeLauncher _launcher = new();
    private readonly ShellActionsClient _client;

    public ShellActionsHostTests()
    {
        _client = new ShellActionsClient(_launcher) { OpenTimeout = Calm };
    }

    public void Dispose()
    {
        _client.Dispose();
        _launcher.ReleaseAll();
    }

    private static async Task Soon(Task task) => await task.WaitAsync(Patience, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Open_reaches_the_shell_with_the_file_and_its_folder()
    {
        await Soon(_client.OpenAsync("C:\\docs\\zażółć ü.docx", "C:\\docs"));

        _launcher.Actions.Opened.Should().Equal(("C:\\docs\\zażółć ü.docx", "C:\\docs"));
    }

    [Fact]
    public async Task Recycle_reaches_the_shell_with_the_paths_and_the_owner_window()
    {
        await Soon(_client.RecycleAsync(["C:\\a.txt", "C:\\b c"], 0x1234));

        var (paths, owner) = _launcher.Actions.Recycled.Should().ContainSingle().Subject;
        paths.Should().Equal("C:\\a.txt", "C:\\b c");
        owner.Should().Be((nint)0x1234);
    }

    [Fact]
    public async Task A_program_that_cannot_be_started_comes_back_as_the_same_exception()
    {
        _launcher.Actions.OpenBehavior = _ => throw new Win32Exception(1155, "No application is associated with the file.");

        var failure = await Assert.ThrowsAsync<Win32Exception>(() => Soon(_client.OpenAsync("C:\\x.zzz", "C:\\")));

        failure.NativeErrorCode.Should().Be(1155);
        failure.Message.Should().Contain("No application");
    }

    [Fact]
    public async Task A_recycle_the_shell_refuses_comes_back_as_an_IOException()
    {
        _launcher.Actions.RecycleBehavior = () => throw new IOException("The Recycle Bin operation was stopped.");

        var failure = await Assert.ThrowsAsync<IOException>(() => Soon(_client.RecycleAsync(["C:\\a"], 0)));

        failure.Message.Should().Contain("stopped");
        _client.Starts.Should().Be(1);
        await Soon(_client.OpenAsync("C:\\ok.txt", "C:\\")); // the host is fine, only that request failed
        _client.Starts.Should().Be(1);
    }

    [Fact]
    public async Task An_open_is_not_held_up_by_a_recycle_waiting_for_the_user()
    {
        var user = new ManualResetEventSlim();
        _launcher.Actions.RecycleBehavior = () => user.Wait(TimeSpan.FromSeconds(30));
        var recycle = _client.RecycleAsync(["C:\\big"], 0);

        await Soon(_client.OpenAsync("C:\\ok.txt", "C:\\"));

        recycle.IsCompleted.Should().BeFalse();
        user.Set();
        await Soon(recycle);
    }

    [Fact]
    public async Task A_shell_that_does_not_answer_an_open_in_time_ends_the_host()
    {
        var hang = new ManualResetEventSlim();
        _launcher.Actions.OpenBehavior = _ => hang.Wait(TimeSpan.FromSeconds(30));

        _client.OpenTimeout = TimeSpan.FromSeconds(1.5);
        var failure = await Assert.ThrowsAsync<IOException>(() => Soon(_client.OpenAsync("C:\\stuck.doc", "C:\\")));
        _client.OpenTimeout = Calm;

        failure.Message.Should().Contain("in time");
        _launcher.Hosts[0].Killed.Should().BeTrue();
        _launcher.Actions.OpenBehavior = _ => { };
        await Soon(_client.OpenAsync("C:\\ok.txt", "C:\\"));
        _client.Starts.Should().Be(2, "the next request gets a new host");
        hang.Set();
    }

    [Fact]
    public async Task Cancelling_a_recycle_ends_the_host_and_the_others_in_it_fail()
    {
        var user = new ManualResetEventSlim();
        _launcher.Actions.RecycleBehavior = () => user.Wait(TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource();
        var recycle = _client.RecycleAsync(["C:\\big"], 0, cancel.Token);
        var other = _client.RecycleAsync(["C:\\other"], 0);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(recycle));
        await Assert.ThrowsAsync<IOException>(() => Soon(other));
        _launcher.Hosts[0].Killed.Should().BeTrue();
        user.Set();
    }

    [Fact]
    public async Task A_host_that_dies_fails_the_request_and_the_next_one_gets_a_new_host()
    {
        _launcher.Actions.OpenBehavior = path => { if (path.Contains("crash", StringComparison.Ordinal)) { throw new CrashException(); } };

        await Assert.ThrowsAsync<IOException>(() => Soon(_client.OpenAsync("C:\\crash.pdf", "C:\\")));
        await Soon(_client.OpenAsync("C:\\ok.txt", "C:\\"));

        _client.Starts.Should().Be(2);
    }

    [Fact]
    public async Task A_host_that_does_not_start_is_reported()
    {
        _launcher.FailNextStart = true;

        var failure = await Assert.ThrowsAsync<IOException>(() => Soon(_client.OpenAsync("C:\\a.txt", "C:\\")));

        failure.Message.Should().Contain("did not start");
        await Soon(_client.OpenAsync("C:\\a.txt", "C:\\"));
    }

    [Fact]
    public async Task After_the_client_is_closed_nothing_starts()
    {
        _client.Dispose();

        await Assert.ThrowsAsync<IOException>(() => Soon(_client.OpenAsync("C:\\a.txt", "C:\\")));
        _launcher.Hosts.Should().BeEmpty();
    }

    [Fact]
    public async Task Closing_the_client_lets_the_host_finish_a_recycle_in_progress_and_then_leave()
    {
        var user = new ManualResetEventSlim();
        _launcher.Actions.RecycleBehavior = () => user.Wait(TimeSpan.FromSeconds(30));
        var recycle = _client.RecycleAsync(["C:\\big"], 0);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        _client.Dispose();

        _launcher.Hosts[0].Stopped.IsSet.Should().BeFalse("the recycle is still running");
        user.Set();
        _launcher.Hosts[0].Stopped.Wait(Patience, TestContext.Current.CancellationToken).Should().BeTrue();
        _launcher.Hosts[0].Killed.Should().BeFalse();
        await Soon(recycle);
    }

    [Fact]
    public void Replies_rebuild_the_exceptions()
    {
        new ActionReply(1).ToException().Should().BeNull();
        new ActionReply(1, ActionError.IO, "disk").ToException().Should().BeOfType<IOException>().Which.Message.Should().Be("disk");
        new ActionReply(1, ActionError.Other, "odd").ToException().Should().BeOfType<InvalidOperationException>();
        var line = ActionLines.Write(new ActionRequest(5, ActionKind.Recycle, Paths: ["C:\\a\nb"], Owner: 9));
        line.Should().NotContain("\n");
        ActionLines.ReadRequest(line)!.Paths.Should().Equal("C:\\a\nb");
        ActionLines.ReadRequest("nonsense").Should().BeNull();
    }

    private sealed class CrashException : Exception;

    private sealed class FakeActions : IShellActions
    {
        public Action<string> OpenBehavior { get; set; } = _ => { };

        public Action RecycleBehavior { get; set; } = () => { };

        public ConcurrentQueue<(string, string)> OpenedQueue { get; } = new();

        public ConcurrentQueue<(string[], nint)> RecycledQueue { get; } = new();

        public IReadOnlyList<(string, string)> Opened => [.. OpenedQueue];

        public IReadOnlyList<(string[], nint)> Recycled => [.. RecycledQueue];

        public void Open(string path, string folder)
        {
            OpenedQueue.Enqueue((path, folder));
            OpenBehavior(path);
        }

        public void Recycle(IReadOnlyList<string> paths, nint owner)
        {
            RecycledQueue.Enqueue(([.. paths], owner));
            RecycleBehavior();
        }
    }

    private sealed class FakeLauncher : IHostLauncher
    {
        public FakeActions Actions { get; } = new();

        public List<InProcessHost> Hosts { get; } = [];

        public bool FailNextStart { get; set; }

        public IHostProcess Start()
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new IOException("No such program.");
            }

            var host = new InProcessHost(Actions);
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

        public InProcessHost(IShellActions actions)
        {
            var toHost = Channel.CreateUnbounded<string>();
            var fromHost = Channel.CreateUnbounded<string>();
            Input = new LineWriter(toHost.Writer);
            Output = new LineReader(fromHost.Reader);
            _hostOut = new LineWriter(fromHost.Writer);
            var server = new ActionsHostServer(new LineReader(toHost.Reader), _hostOut, new Crashing(actions, this)) { Linger = TimeSpan.FromSeconds(15) };
            new Thread(() =>
            {
                try
                {
                    server.Run();
                }
                finally
                {
                    _hostOut.Dispose();
                    Stopped.Set();
                }
            })
            { IsBackground = true, Name = "Fake actions host" }.Start();
        }

        public int Id => 4343;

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

        /// <summary>A crash is a process that is simply gone: its output closes and nothing more is answered.</summary>
        private sealed class Crashing(IShellActions inner, InProcessHost host) : IShellActions
        {
            public void Open(string path, string folder) => Guard(() => inner.Open(path, folder));

            public void Recycle(IReadOnlyList<string> paths, nint owner) => Guard(() => inner.Recycle(paths, owner));

            private void Guard(Action action)
            {
                try
                {
                    action();
                }
                catch (CrashException)
                {
                    host.Kill();
                    host.Killed = false;
                    throw new IOException("crashed"); // never seen: the pipe is closed first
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
