using System.Diagnostics;
using Serilog;

namespace PlainCommander.Core.ShellHost;

/// <summary>A running shell host, as the client sees it: two text streams and a way to end it.</summary>
public interface IHostProcess : IDisposable
{
    int Id { get; }

    /// <summary>Requests to the host, one line each.</summary>
    TextWriter Input { get; }

    /// <summary>The host's answers; ends when the host does.</summary>
    TextReader Output { get; }

    /// <summary>Ends the host and anything it started, at once.</summary>
    void Kill();
}

/// <summary>Starts hosts. The app's implementation runs its own exe with <c>--shell-host</c>.</summary>
public interface IHostLauncher
{
    IHostProcess Start();
}

/// <summary>
/// Runs a program as a host: its stdin and stdout are the pipe. <paramref name="killTree"/> false when the host starts
/// programs the user wants to keep (ending a stuck host must not end the documents it opened).
/// </summary>
public sealed class ProcessHostLauncher(string program, IReadOnlyList<string> arguments, bool killTree = true) : IHostLauncher
{
    public IHostProcess Start()
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = HostLines.Utf8,
            StandardOutputEncoding = HostLines.Utf8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var process = Process.Start(start) ?? throw new IOException("The shell host did not start.");
        return new HostProcess(process, killTree);
    }

    private sealed class HostProcess(Process process, bool killTree) : IHostProcess
    {
        public int Id { get; } = process.Id;

        public TextWriter Input => process.StandardInput;

        public TextReader Output => process.StandardOutput;

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: killTree);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
        }

        public void Dispose() => process.Dispose();
    }
}

public enum ShellMenuOutcome
{
    /// <summary>The menu was shown and closed without a command.</summary>
    Closed,

    /// <summary>The user picked a command and the host ran it.</summary>
    Invoked,

    /// <summary>The extensions took too long to build the menu: the host was ended.</summary>
    TimedOut,

    /// <summary>The host could not start, died, or could not show the menu.</summary>
    Failed,

    /// <summary>Another menu is still being built or is on screen: this request was ignored.</summary>
    Busy,
}

/// <param name="HostProcessId">The host that served the request, 0 when none did.</param>
/// <param name="Detail">Failed: what went wrong, for the log.</param>
public readonly record struct ShellMenuResult(ShellMenuOutcome Outcome, int HostProcessId = 0, string? Detail = null);

/// <summary>
/// The app's side of the shell host: the Windows context menu is built and shown in a process of its own, so that a
/// shell extension that hangs or crashes cannot take the app down. Never blocks the caller's thread. A host that
/// takes longer than <see cref="ShowTimeout"/> to get the menu on screen is ended; one that ran a command is left
/// alone (its dialogs and its clipboard are its own) and the next menu gets a new host.
/// </summary>
public sealed class ShellHostClient : IDisposable
{
    private readonly IHostLauncher _launcher;
    private readonly Action<int>? _starting;
    private readonly Lock _lock = new();
    private Host? _current;
    private bool _disposed;
    private int _nextId;

    /// <param name="starting">Called with the host's process id before each request (the app lets it take the foreground).</param>
    public ShellHostClient(IHostLauncher launcher, Action<int>? starting = null)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _starting = starting;
    }

    /// <summary>From the request to the menu being on screen. Past this the host is taken for stuck and ended.</summary>
    public TimeSpan ShowTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public async Task<ShellMenuResult> ShowMenuAsync(IReadOnlyList<string> paths, int x, int y, long owner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Host host;
        int id;
        Task<ShellMenuResult> answer;
        lock (_lock)
        {
            if (_disposed)
            {
                return new ShellMenuResult(ShellMenuOutcome.Failed, Detail: "The client is closed.");
            }

            if (_current is { Phase: Phase.Building or Phase.Showing })
            {
                return new ShellMenuResult(ShellMenuOutcome.Busy, _current.ProcessId);
            }

            if (_current is null or { Ended: true } or { Retired: true })
            {
                try
                {
                    _current = StartHost();
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Log.Warning(ex, "The shell host did not start");
                    return new ShellMenuResult(ShellMenuOutcome.Failed, Detail: ex.Message);
                }
            }

            host = _current;
            id = ++_nextId;
            answer = host.Begin(id);
        }

        try
        {
            _starting?.Invoke(host.ProcessId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug(ex, "Could not let the shell host take the foreground");
        }

        if (!host.TrySend(new HostMessage(HostMessageType.Menu, id, paths, x, y, owner)))
        {
            host.Fail(id, "The shell host closed its pipe.");
            return await answer.ConfigureAwait(false);
        }

        host.StartShowTimer(id, ShowTimeout);
        using var cancelled = cancellationToken.Register(() => host.TrySend(new HostMessage(HostMessageType.Cancel, id)));
        return await answer.ConfigureAwait(false);
    }

    /// <summary>
    /// Lets go: a host that is idle or has a menu up is told to close (it exits); one still building a menu is
    /// ended; one that ran a command is left to finish, its dialogs are the user's.
    /// </summary>
    public void Dispose()
    {
        Host? host;
        lock (_lock)
        {
            _disposed = true;
            host = _current;
            _current = null;
        }

        host?.Release();
    }

    private Host StartHost()
    {
        var process = _launcher.Start();
        var host = new Host(process);
        host.StartReading();
        return host;
    }

    private enum Phase
    {
        Idle,
        Building,
        Showing,
        Invoking,
    }

    private sealed class Host
    {
        private readonly IHostProcess _process;
        private readonly Lock _state = new();
        private readonly Lock _write = new();
        private TaskCompletionSource<ShellMenuResult>? _pending;
        private CancellationTokenSource? _timer;
        private int _requestId;
        private bool _chosen;
        private bool _killed;

        public Host(IHostProcess process)
        {
            _process = process;
        }

        public int ProcessId => _process.Id;

        public Phase Phase { get; private set; }

        /// <summary>The host will not take another menu (it ran a command), or is gone.</summary>
        public bool Retired { get; private set; }

        public bool Ended { get; private set; }

        /// <summary>Starts reading what the host says.</summary>
        public void StartReading() => _ = Task.Run(ReadAsync);

        public Task<ShellMenuResult> Begin(int id)
        {
            lock (_state)
            {
                _requestId = id;
                _chosen = false;
                Phase = Phase.Building;
                _pending = new TaskCompletionSource<ShellMenuResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _pending.Task;
            }
        }

        public bool TrySend(HostMessage message)
        {
            try
            {
                lock (_write)
                {
                    _process.Input.WriteLine(HostLines.Write(message));
                    _process.Input.Flush();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }

        public void StartShowTimer(int id, TimeSpan limit)
        {
            CancellationTokenSource timer;
            lock (_state)
            {
                if (_requestId != id || Phase != Phase.Building)
                {
                    return; // it is shown already (or over)
                }

                _timer = timer = new CancellationTokenSource();
            }

            _ = Task.Delay(limit, timer.Token).ContinueWith(
                t =>
                {
                    if (t.IsCanceled)
                    {
                        return;
                    }

                    bool stuck;
                    lock (_state)
                    {
                        stuck = _requestId == id && Phase == Phase.Building;
                    }

                    if (stuck)
                    {
                        Log.Warning("The shell host did not show its menu in {Seconds} s: ending it", (int)limit.TotalSeconds);
                        End(new ShellMenuResult(ShellMenuOutcome.TimedOut, ProcessId));
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        public void Fail(int id, string detail)
        {
            lock (_state)
            {
                if (_requestId != id)
                {
                    return;
                }
            }

            End(new ShellMenuResult(ShellMenuOutcome.Failed, ProcessId, detail));
        }

        /// <summary>The client lets go (see <see cref="ShellHostClient.Dispose"/>).</summary>
        public void Release()
        {
            bool building;
            lock (_state)
            {
                building = Phase == Phase.Building;
            }

            if (building)
            {
                End(new ShellMenuResult(ShellMenuOutcome.Failed, ProcessId, "The app is closing."));
                return;
            }

            try
            {
                _process.Input.Close(); // the host closes a menu that is up, and exits unless a command runs in it
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // already closed
            }
        }

        private void End(ShellMenuResult result)
        {
            lock (_state)
            {
                if (!_killed)
                {
                    _killed = true;
                    Retired = true;
                    Ended = true;
                }
            }

            _process.Kill();
            Complete(result);
        }

        private void Complete(ShellMenuResult result)
        {
            TaskCompletionSource<ShellMenuResult>? pending;
            lock (_state)
            {
                pending = _pending;
                _pending = null;
                _timer?.Cancel();
                Phase = Phase.Idle;
            }

            pending?.TrySetResult(result);
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await _process.Output.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (HostLines.Read(line) is { } message)
                    {
                        Handle(message);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the host went away mid-line: the same as its end
            }

            bool unfinished;
            lock (_state)
            {
                Ended = true;
                Retired = true;
                unfinished = _pending is not null;
            }

            if (unfinished)
            {
                Log.Warning("The shell host ended while a menu was open");
                Complete(new ShellMenuResult(ShellMenuOutcome.Failed, ProcessId, "The shell host ended."));
            }

            _process.Dispose();
        }

        private void Handle(HostMessage message)
        {
            switch (message.Type)
            {
                case HostMessageType.Shown:
                    lock (_state)
                    {
                        if (message.Id == _requestId && Phase == Phase.Building)
                        {
                            Phase = Phase.Showing;
                            _timer?.Cancel();
                        }
                    }

                    break;
                case HostMessageType.Chosen:
                    lock (_state)
                    {
                        if (message.Id == _requestId)
                        {
                            _chosen = true;
                            Phase = Phase.Invoking;
                            Retired = true;
                            _timer?.Cancel();
                        }
                    }

                    break;
                case HostMessageType.Done:
                    bool invoked;
                    lock (_state)
                    {
                        if (message.Id != _requestId)
                        {
                            return;
                        }

                        invoked = _chosen;
                    }

                    if (message.Error is not null)
                    {
                        Log.Warning("The shell host could not show the menu: {Error}", message.Error);
                        Complete(new ShellMenuResult(ShellMenuOutcome.Failed, ProcessId, message.Error));
                    }
                    else
                    {
                        Complete(new ShellMenuResult(invoked ? ShellMenuOutcome.Invoked : ShellMenuOutcome.Closed, ProcessId));
                    }

                    break;
                case HostMessageType.Ready:
                    Log.Debug("The shell host {Pid} is ready", ProcessId);
                    break;
            }
        }
    }
}
