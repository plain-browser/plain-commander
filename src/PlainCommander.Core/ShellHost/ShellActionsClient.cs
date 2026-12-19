using System.Collections.Concurrent;
using Serilog;

namespace PlainCommander.Core.ShellHost;

/// <summary>
/// The app's side of the actions host (<see cref="ActionsHostServer"/>): opening files and the shell's Recycle Bin run in
/// a process of its own. One long-lived host serves every request; it is started by the first. A request that is
/// cancelled, or that the host does not answer in time, ends the host (a program it opened keeps running: only the
/// host dies), and the requests still in it fail with an <see cref="IOException"/>. Never blocks a caller's thread
/// beyond <see cref="OpenAsync"/>/<see cref="RecycleAsync"/> being awaited.
/// </summary>
public sealed class ShellActionsClient : IDisposable
{
    private readonly IHostLauncher _launcher;
    private readonly Action<int>? _starting;
    private readonly Lock _lock = new();
    private Session? _session;
    private bool _disposed;
    private int _nextId;

    /// <param name="starting">Called with the host's process id before each request (the app lets it take the foreground).</param>
    public ShellActionsClient(IHostLauncher launcher, Action<int>? starting = null)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _starting = starting;
    }

    /// <summary>
    /// How long the shell may take to start a program. Long, because a program that needs the user's consent (UAC)
    /// keeps the call waiting for as long as the user thinks.
    /// </summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How many times the host has been started (for tests and the log).</summary>
    public int Starts { get; private set; }

    public Task OpenAsync(string path, string folder, CancellationToken cancellationToken = default) =>
        RunAsync(new ActionRequest(0, ActionKind.Open, path, folder), OpenTimeout, cancellationToken);

    /// <summary>No time limit: the shell may be asking the user something. Cancelling ends the host.</summary>
    public Task RecycleAsync(IReadOnlyList<string> paths, long owner, CancellationToken cancellationToken = default) =>
        RunAsync(new ActionRequest(0, ActionKind.Recycle, Paths: paths, Owner: owner), null, cancellationToken);

    private async Task RunAsync(ActionRequest template, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Session session;
        Pending pending;
        lock (_lock)
        {
            if (_disposed)
            {
                throw new IOException("The shell helper is closed.");
            }

            if (_session is null or { Dead: true })
            {
                try
                {
                    _session = new Session(_launcher.Start());
                    Starts++;
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Log.Warning(ex, "The shell actions host did not start");
                    throw new IOException("The shell helper did not start: " + ex.Message, ex);
                }
            }

            session = _session;
            pending = session.Add(template with { Id = ++_nextId });
        }

        try
        {
            _starting?.Invoke(session.ProcessId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug(ex, "Could not let the shell actions host take the foreground");
        }

        if (!session.Send(pending))
        {
            session.End(new IOException("The shell helper closed its pipe."), pending);
            await pending.Done.Task.ConfigureAwait(false);
            return;
        }

        using var cancelled = cancellationToken.Register(() => session.End(new OperationCanceledException(cancellationToken), pending));
        using var limit = timeout is { } t ? new CancellationTokenSource(t) : null;
        using var expired = limit?.Token.Register(() =>
        {
            Log.Warning("The shell actions host did not answer {Kind} in {Seconds} s: ending it", template.Kind, (int)timeout!.Value.TotalSeconds);
            session.End(new IOException("The shell did not answer in time."), pending);
        });
        await pending.Done.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        Session? session;
        lock (_lock)
        {
            _disposed = true;
            session = _session;
            _session = null;
        }

        session?.Close();
    }

    private sealed class Pending(ActionRequest request)
    {
        public ActionRequest Request { get; } = request;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Session
    {
        private readonly IHostProcess _process;
        private readonly ConcurrentDictionary<int, Pending> _pending = new();
        private readonly Lock _write = new();
        private int _ended;

        public Session(IHostProcess process)
        {
            _process = process;
            _ = Task.Run(ReadAsync);
        }

        public int ProcessId => _process.Id;

        public bool Dead => Volatile.Read(ref _ended) != 0;

        public Pending Add(ActionRequest request)
        {
            var pending = new Pending(request);
            _pending[request.Id] = pending;
            return pending;
        }

        public bool Send(Pending pending)
        {
            try
            {
                lock (_write)
                {
                    _process.Input.WriteLine(ActionLines.Write(pending.Request));
                    _process.Input.Flush();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>Ends the host. <paramref name="culprit"/> fails with <paramref name="why"/>, the others with a note that the host is gone.</summary>
        public void End(Exception why, Pending culprit)
        {
            var first = Interlocked.Exchange(ref _ended, 1) == 0;

            // Before the kill: the end of the host's output makes the reader fail everything with a plain IOException,
            // and the request that was cancelled must get its cancellation, not that.
            FailAll(new IOException("The shell helper was ended."), culprit, why);
            if (first)
            {
                _process.Kill();
            }
        }

        /// <summary>The app is closing: the host finishes what it has (a recycle the user started) and leaves.</summary>
        public void Close()
        {
            try
            {
                _process.Input.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // already closed
            }
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await _process.Output.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (ActionLines.ReadReply(line) is { } reply && _pending.TryRemove(reply.Id, out var pending))
                    {
                        if (reply.ToException() is { } error)
                        {
                            pending.Done.TrySetException(error);
                        }
                        else
                        {
                            pending.Done.TrySetResult();
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the host went away mid-line: the same as its end
            }

            Interlocked.Exchange(ref _ended, 1);
            if (!_pending.IsEmpty)
            {
                Log.Warning("The shell actions host ended with {Count} requests open", _pending.Count);
            }

            FailAll(new IOException("The shell helper ended."), null, null);
            _process.Dispose();
        }

        private void FailAll(Exception others, Pending? culprit, Exception? culpritWhy)
        {
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    pending.Done.TrySetException(pending == culprit && culpritWhy is not null ? culpritWhy : new IOException(others.Message, others));
                }
            }
        }
    }
}

/// <summary>The shell's Recycle Bin engine, run in the actions host. Cancelling the operation ends the host.</summary>
public sealed class HostRecycleBin(ShellActionsClient client, Func<nint> owner) : Operations.IRecycleBin
{
    public Task RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        client.RecycleAsync(paths, owner(), cancellationToken);
}
