using System.Collections.Concurrent;
using PlainCommander.Core.Details;
using Serilog;

namespace PlainCommander.Core.ShellHost;

/// <summary>
/// File properties read in a process of its own (<see cref="DetailsHostServer"/>), so that a property handler that
/// crashes or hangs cannot take the app down. <see cref="Read"/> is called from many worker threads at once and blocks
/// only its own caller. A host that does not answer in <see cref="ReadTimeout"/> is ended and its oldest request
/// (the likely culprit) is not asked again; one that dies takes the requests it held with it, and after
/// <see cref="MaxDeaths"/> deaths within <see cref="DeathWindow"/> the host is left alone for that long.
/// Never throws; what could not be read is <see cref="FileDetails.None"/>.
/// </summary>
public sealed class DetailsHostClient : IFileDetailsProvider, IDisposable
{
    private readonly IHostLauncher _launcher;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _poisoned = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTime> _deaths = new();
    private readonly Func<DateTime> _now;
    private Session? _session;
    private bool _disposed;
    private int _nextId;

    public DetailsHostClient(IHostLauncher launcher, Func<DateTime>? now = null)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>How long one file may take before the host is taken for stuck.</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public int MaxDeaths { get; init; } = 3;

    public TimeSpan DeathWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How many times the host has been started (for tests and the log).</summary>
    public int Starts { get; private set; }

    public FileDetails Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Session session;
            Pending pending;
            lock (_lock)
            {
                if (_disposed || _poisoned.Contains(path) || DeathsRecently() >= MaxDeaths)
                {
                    return FileDetails.None;
                }

                if (_session is null or { Dead: true })
                {
                    try
                    {
                        _session = new Session(this, _launcher.Start());
                        Starts++;
                    }
                    catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        Log.Warning(ex, "The details host did not start");
                        RecordDeath();
                        return FileDetails.None;
                    }
                }

                session = _session;
                pending = session.Add(++_nextId, path);
            }

            if (!session.Send(pending))
            {
                session.Lose(pending);
            }
            else if (!pending.Done.Wait(ReadTimeout))
            {
                session.Stuck(pending);
            }

            switch (pending.Outcome)
            {
                case Outcome.Answered:
                    return pending.Details ?? FileDetails.None;
                case Outcome.Retry when attempt == 0:
                    continue; // the host was ended for another file's sake
                default:
                    return FileDetails.None;
            }
        }

        return FileDetails.None;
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

    private int DeathsRecently()
    {
        var cutoff = _now() - DeathWindow;
        while (_deaths.Count > 0 && _deaths.Peek() < cutoff)
        {
            _deaths.Dequeue();
        }

        return _deaths.Count;
    }

    private void RecordDeath()
    {
        lock (_lock)
        {
            _deaths.Enqueue(_now());
        }
    }

    private void Poison(string path)
    {
        lock (_lock)
        {
            _poisoned.Add(path);
        }
    }

    private enum Outcome
    {
        Waiting,
        Answered,
        Retry,
        Failed,
    }

    private sealed class Pending(int id, string path, long order)
    {
        public int Id { get; } = id;

        public string Path { get; } = path;

        public long Order { get; } = order;

        public ManualResetEventSlim Done { get; } = new();

        public Outcome Outcome { get; set; }

        public FileDetails? Details { get; set; }
    }

    private sealed class Session
    {
        private readonly DetailsHostClient _owner;
        private readonly IHostProcess _process;
        private readonly ConcurrentDictionary<int, Pending> _pending = new();
        private readonly Lock _write = new();
        private long _order;
        private int _ended;

        public Session(DetailsHostClient owner, IHostProcess process)
        {
            _owner = owner;
            _process = process;
            _ = Task.Run(ReadAsync);
        }

        public bool Dead => Volatile.Read(ref _ended) != 0;

        public Pending Add(int id, string path)
        {
            var pending = new Pending(id, path, Interlocked.Increment(ref _order));
            _pending[id] = pending;
            return pending;
        }

        public bool Send(Pending pending)
        {
            try
            {
                lock (_write)
                {
                    _process.Input.WriteLine(DetailsLines.Write(new DetailsRequest(pending.Id, pending.Path)));
                    _process.Input.Flush();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>The host did not take the request: it is gone.</summary>
        public void Lose(Pending pending) => End("closed its pipe", pending);

        /// <summary>No answer in time: the host is ended; the oldest request is the one not to ask again.</summary>
        public void Stuck(Pending pending)
        {
            if (pending.Done.IsSet)
            {
                return; // answered while we were deciding
            }

            var oldest = _pending.Values.MinBy(p => p.Order) ?? pending;
            Log.Warning("The details host did not answer in {Seconds} s; ending it. Not asking again for {Path}", (int)_owner.ReadTimeout.TotalSeconds, oldest.Path);
            _owner.Poison(oldest.Path);
            End("was stuck", oldest);
        }

        public void Close()
        {
            Interlocked.Exchange(ref _ended, 1);
            try
            {
                _process.Input.Close(); // the host sees the end of its input and exits
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // already closed
            }

            Finish(Outcome.Failed, except: null);
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await _process.Output.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (DetailsLines.ReadReply(line) is { } reply && _pending.TryRemove(reply.Id, out var pending))
                    {
                        pending.Details = reply.Details;
                        pending.Outcome = Outcome.Answered;
                        pending.Done.Set();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the host went away mid-line: the same as its end
            }

            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                // It died by itself while holding requests: those are not asked again (any of them may be the cause).
                foreach (var pending in _pending.Values)
                {
                    _owner.Poison(pending.Path);
                }

                if (!_pending.IsEmpty)
                {
                    Log.Warning("The details host ended while reading {Count} files", _pending.Count);
                    _owner.RecordDeath();
                }

                Finish(Outcome.Failed, except: null);
            }

            _process.Dispose();
        }

        private void End(string why, Pending trigger)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                trigger.Outcome = trigger.Outcome == Outcome.Waiting ? Outcome.Retry : trigger.Outcome;
                trigger.Done.Set();
                return;
            }

            Log.Debug("The details host {Why}", why);
            _owner.RecordDeath();
            _process.Kill();
            Finish(Outcome.Retry, except: trigger);
            trigger.Outcome = Outcome.Failed;
            trigger.Done.Set();
        }

        /// <summary>Releases every waiting reader: they ask again (Retry) or give up (Failed).</summary>
        private void Finish(Outcome outcome, Pending? except)
        {
            foreach (var (id, pending) in _pending)
            {
                if (pending == except || !_pending.TryRemove(id, out _))
                {
                    continue;
                }

                pending.Outcome = outcome;
                pending.Done.Set();
            }
        }
    }
}
