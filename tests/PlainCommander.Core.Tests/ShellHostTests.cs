using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using PlainCommander.Core.ShellHost;
using Xunit;

namespace PlainCommander.Core.Tests;

public sealed class ShellHostTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The limit while nothing is meant to hang: a slow build machine must not trip it.</summary>
    private static readonly TimeSpan Calm = TimeSpan.FromSeconds(30);

    static ShellHostTests()
    {
        // These tests block threads of the pool (the clients wait for answers) while the fake host that answers them
        // also needs pool threads. A two-core build machine starts new ones slowly, and the limits of a hang case
        // then run out on requests that were fine: the real host is a process of its own and never competes.
        ThreadPool.SetMinThreads(64, 64);
    }

    private readonly FakeLauncher _launcher = new();
    private readonly ShellHostClient _client;

    public ShellHostTests()
    {
        _client = new ShellHostClient(_launcher) { ShowTimeout = Calm };
    }

    public void Dispose()
    {
        _client.Dispose();
        _launcher.ReleaseAll();
    }

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(Patience, TestContext.Current.CancellationToken);

    private Task<ShellMenuResult> Menu(CancellationToken token = default) => _client.ShowMenuAsync(["C:\\a.txt", "C:\\b ü.txt"], 120, 340, 0x1234, token);

    [Fact]
    public void Messages_are_one_line_and_survive_any_file_name()
    {
        var message = new HostMessage(HostMessageType.Menu, 7, ["C:\\a\nb.txt", "D:\\zażółć \"x\".txt"], 5, -3, 99);

        var line = HostLines.Write(message);

        line.Should().NotContain("\n");
        line.Should().Contain("\"type\":\"menu\"");
        var back = HostLines.Read(line)!;
        back.Type.Should().Be(HostMessageType.Menu);
        back.Paths.Should().Equal(message.Paths!);
        (back.Id, back.X, back.Y, back.Owner).Should().Be((7, 5, -3, 99L));
        HostLines.Read("not json").Should().BeNull();
        HostLines.Read(string.Empty).Should().BeNull();
    }

    [Fact]
    public async Task A_menu_the_user_closes_gives_closed_and_the_request_reaches_the_runner()
    {
        var runner = _launcher.Next(r => r.ShowThenWaitForUser());

        var result = Menu();
        await runner.IsShown.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        runner.UserDone.Set();

        (await Soon(result)).Outcome.Should().Be(ShellMenuOutcome.Closed);
        var seen = runner.Requests.Should().ContainSingle().Subject;
        seen.Paths.Should().Equal("C:\\a.txt", "C:\\b ü.txt");
        (seen.X, seen.Y, seen.Owner).Should().Be((120, 340, 0x1234L));
    }

    [Fact]
    public async Task A_second_menu_while_one_is_up_is_ignored()
    {
        var runner = _launcher.Next(r => r.ShowThenWaitForUser());
        var first = Menu();
        await runner.IsShown.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Busy);

        runner.UserDone.Set();
        (await Soon(first)).Outcome.Should().Be(ShellMenuOutcome.Closed);
        _launcher.Starts.Should().Be(1);
    }

    [Fact]
    public async Task The_next_menu_reuses_a_host_that_ran_nothing()
    {
        _launcher.Next(r => r.Closes());

        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed);
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed);

        _launcher.Starts.Should().Be(1);
    }

    [Fact]
    public async Task A_command_retires_the_host_and_the_next_menu_gets_a_new_one()
    {
        var first = _launcher.Next(r => r.PicksCommand());
        _launcher.Next(r => r.PicksCommand());

        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Invoked);
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Invoked);

        _launcher.Starts.Should().Be(2);
        first.Requests.Should().ContainSingle("the retired host took no second menu");
    }

    [Fact]
    public async Task A_retired_host_stays_while_a_window_of_a_command_is_open_and_then_exits()
    {
        var runner = _launcher.Next(r => r.PicksCommand());
        runner.Windows = true;
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Invoked);

        await Task.Delay(400, TestContext.Current.CancellationToken); // well past the linger
        _launcher.Hosts[0].Stopped.IsSet.Should().BeFalse("a dialog the command opened is still up");

        runner.Windows = false;
        _launcher.Hosts[0].Stopped.Wait(Patience, TestContext.Current.CancellationToken).Should().BeTrue();
        runner.ShutdownCalled.Should().BeTrue("the clipboard is handed over before the host exits");
    }

    [Fact]
    public async Task A_host_that_cannot_build_the_menu_in_time_is_ended_and_the_next_menu_starts_another()
    {
        var stuck = _launcher.Next(r => r.HangsBeforeShowing());
        _launcher.Next(r => r.Closes());

        _client.ShowTimeout = TimeSpan.FromSeconds(1.5);
        var result = await Soon(Menu());
        _client.ShowTimeout = Calm;

        result.Outcome.Should().Be(ShellMenuOutcome.TimedOut);
        _launcher.Hosts[0].Killed.Should().BeTrue();
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed);
        _launcher.Starts.Should().Be(2);
        stuck.Release();
    }

    [Fact]
    public async Task A_host_that_dies_is_reported_and_replaced()
    {
        var doomed = _launcher.Next(r => r.HangsBeforeShowing());
        _launcher.Next(r => r.Closes());

        var pending = Menu();
        await doomed.Entered.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        _launcher.Hosts[0].Kill(); // the process was killed or crashed

        (await Soon(pending)).Outcome.Should().Be(ShellMenuOutcome.Failed);
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed);
        _launcher.Starts.Should().Be(2);
        doomed.Release();
    }

    [Fact]
    public async Task A_shell_error_is_reported_and_the_host_stays_usable()
    {
        _launcher.Next(r => r.Throws("The extension said no"));

        var failed = await Soon(Menu());

        failed.Outcome.Should().Be(ShellMenuOutcome.Failed);
        failed.Detail.Should().Contain("The extension said no");
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed, "the host is fine, only that menu failed");
        _launcher.Starts.Should().Be(1);
    }

    [Fact]
    public async Task Cancelling_closes_the_menu_that_is_up()
    {
        var runner = _launcher.Next(r => r.ShowThenWaitForUser());
        using var cancel = new CancellationTokenSource();
        var result = Menu(cancel.Token);
        await runner.IsShown.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();

        (await Soon(result)).Outcome.Should().Be(ShellMenuOutcome.Closed);
        runner.CancelCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_host_that_did_not_start_is_reported_and_tried_again()
    {
        _launcher.FailNextStart = true;
        _launcher.Next(r => r.Closes());

        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Failed);
        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Closed);
    }

    [Fact]
    public async Task Closing_the_client_lets_an_idle_host_exit()
    {
        _launcher.Next(r => r.Closes());
        await Soon(Menu());

        _client.Dispose();

        _launcher.Hosts[0].Stopped.Wait(Patience, TestContext.Current.CancellationToken).Should().BeTrue();
        _launcher.Hosts[0].Killed.Should().BeFalse("it left by itself");
    }

    [Fact]
    public async Task Closing_the_client_ends_a_host_that_is_still_building_a_menu()
    {
        var stuck = _launcher.Next(r => r.HangsBeforeShowing());
        var pending = Menu();
        await stuck.Entered.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        _client.Dispose();

        (await Soon(pending)).Outcome.Should().Be(ShellMenuOutcome.Failed);
        _launcher.Hosts[0].Killed.Should().BeTrue();
        stuck.Release();
    }

    [Fact]
    public async Task After_the_client_is_closed_nothing_starts()
    {
        _client.Dispose();

        (await Soon(Menu())).Outcome.Should().Be(ShellMenuOutcome.Failed);
        _launcher.Starts.Should().Be(0);
    }

    /// <summary>Starts hosts that are a <see cref="ShellHostServer"/> on a thread, joined to the client by real pipes.</summary>
    private sealed class FakeLauncher : IHostLauncher
    {
        private readonly Queue<ScriptedRunner> _runners = new();

        public List<InProcessHost> Hosts { get; } = [];

        public int Starts => Hosts.Count;

        public bool FailNextStart { get; set; }

        public ScriptedRunner Next(Action<ScriptedRunner> script)
        {
            var runner = new ScriptedRunner();
            script(runner);
            _runners.Enqueue(runner);
            return runner;
        }

        public IHostProcess Start()
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new IOException("No such program.");
            }

            var host = new InProcessHost(_runners.Count > 0 ? _runners.Dequeue() : new ScriptedRunner(), Hosts.Count + 1000);
            Hosts.Add(host);
            return host;
        }

        public void ReleaseAll()
        {
            foreach (var runner in _runners)
            {
                runner.Release();
            }

            foreach (var host in Hosts)
            {
                host.Runner.Release();
            }
        }
    }

    private sealed class InProcessHost : IHostProcess
    {
        private readonly TextWriter _hostOut;

        public InProcessHost(ScriptedRunner runner, int id)
        {
            Runner = runner;
            Id = id;
            var toHost = Channel.CreateUnbounded<string>();
            var fromHost = Channel.CreateUnbounded<string>();
            Input = new LineWriter(toHost.Writer);
            Output = new LineReader(fromHost.Reader);
            _hostOut = new LineWriter(fromHost.Writer);
            var server = new ShellHostServer(new LineReader(toHost.Reader), _hostOut, runner)
            {
                Linger = TimeSpan.FromMilliseconds(100),
                PumpInterval = TimeSpan.FromMilliseconds(10),
            };
            new Thread(() =>
            {
                try
                {
                    server.Run();
                }
                finally
                {
                    _hostOut.Dispose(); // a process that ends closes its stdout: the app sees the end
                    Stopped.Set();
                }
            })
            { IsBackground = true, Name = "Fake shell host" }.Start();
        }

        public ScriptedRunner Runner { get; }

        public int Id { get; }

        public TextWriter Input { get; }

        public TextReader Output { get; }

        public bool Killed { get; private set; }

        public ManualResetEventSlim Stopped { get; } = new();

        public void Kill()
        {
            Killed = true;
            _hostOut.Dispose(); // the app sees the end of the host's output
            Input.Dispose(); // and the host the end of its input
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A pipe's text end that reads what the other end wrote and then ends, as a closed pipe does.</summary>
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

    private sealed class ScriptedRunner : IShellMenuRunner, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private Func<HostMessage, Action, Action, bool> _show = static (_, shown, _) => { shown(); return false; };
        private int _cancels;

        public List<HostMessage> Requests { get; } = [];

        public TaskCompletionSource IsShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim UserDone { get; } = new();

        public bool Windows { get; set; }

        public bool ShutdownCalled { get; private set; }

        public int CancelCount => Volatile.Read(ref _cancels);

        public void Closes() => _show = static (_, shown, _) => { shown(); return false; };

        public void PicksCommand() => _show = static (_, shown, chosen) => { shown(); chosen(); return true; };

        public void ShowThenWaitForUser() => _show = (_, shown, _) =>
        {
            shown();
            IsShown.TrySetResult();
            WaitHandle.WaitAny([UserDone.WaitHandle, _cancelled.WaitHandle], Patience);
            return false;
        };

        public void HangsBeforeShowing() => _show = (_, _, _) =>
        {
            Entered.TrySetResult();
            _released.Wait(Patience);
            return false;
        };

        public void Throws(string message) => _show = (_, _, _) =>
        {
            Closes(); // only that menu fails
            throw new InvalidOperationException(message);
        };

        private readonly ManualResetEventSlim _cancelled = new();

        public void Release()
        {
            _released.Set();
            UserDone.Set();
            _cancelled.Set();
        }

        /// <summary>Frees every thread still waiting in the script; the events themselves go with the process (a late waiter must not hit a disposed one).</summary>
        public void Dispose() => Release();

        public bool ShowMenu(HostMessage request, Action shown, Action chosen, Func<bool> cancelled)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return _show(request, shown, chosen);
        }

        public void Cancel()
        {
            Interlocked.Increment(ref _cancels);
            _cancelled.Set();
        }

        public void Pump()
        {
        }

        public bool HasWindows() => Windows;

        public void Shutdown() => ShutdownCalled = true;
    }
}
