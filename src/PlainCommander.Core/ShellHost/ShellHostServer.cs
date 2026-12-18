using System.Collections.Concurrent;
using Serilog;

namespace PlainCommander.Core.ShellHost;

/// <summary>What the host asks of the system. The app's implementation is Windows' own context menu.</summary>
public interface IShellMenuRunner
{
    /// <summary>
    /// Builds the menu of <paramref name="request"/>, calls <paramref name="shown"/> once the extensions have added
    /// their items, shows it, and when the user picks a command calls <paramref name="chosen"/> and runs it.
    /// <paramref name="cancelled"/> is true once the app has withdrawn the request: a menu not up yet is not shown.
    /// Returns whether a command ran; throws what the shell throws. Runs on the host's main thread.
    /// </summary>
    bool ShowMenu(HostMessage request, Action shown, Action chosen, Func<bool> cancelled);

    /// <summary>Closes the menu that is up. Called from any thread.</summary>
    void Cancel();

    /// <summary>Handles the windows' messages. Called on the main thread whenever it has nothing else to do.</summary>
    void Pump();

    /// <summary>True while a window of this process is on screen (the dialog of a command).</summary>
    bool HasWindows();

    /// <summary>The host is about to exit: hands over what it owns (the clipboard).</summary>
    void Shutdown();
}

/// <summary>
/// The host's side of the pipe: reads requests on one thread, runs menus on the main thread. A host that ran a command
/// does not take another menu: it stays until its windows have been closed for a while, then exits, so a dialog a
/// command opened (Properties, an archiver's progress) and the clipboard a Copy filled outlive the menu.
/// </summary>
public sealed class ShellHostServer
{
    private readonly TextReader _in;
    private readonly TextWriter _out;
    private readonly IShellMenuRunner _runner;
    private readonly BlockingCollection<HostMessage?> _requests = [];
    private readonly Lock _send = new();
    private int _cancelledUpTo;

    public ShellHostServer(TextReader input, TextWriter output, IShellMenuRunner runner)
    {
        _in = input ?? throw new ArgumentNullException(nameof(input));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    /// <summary>How long a retired host waits without a window before it exits.</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the main thread handles messages while idle.</summary>
    public TimeSpan PumpInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Serves until the app closes the pipe (and nothing of a command is left on screen).</summary>
    public int Run()
    {
        var reader = new Thread(ReadRequests) { IsBackground = true, Name = "Shell host input" };
        reader.Start();
        Send(new HostMessage(HostMessageType.Ready));

        var retired = false;
        var eof = false;
        long? quietSince = null;
        while (true)
        {
            if (_requests.TryTake(out var message, PumpInterval))
            {
                if (message is null)
                {
                    eof = true;
                }
                else if (message.Type == HostMessageType.Menu && !retired)
                {
                    retired = Serve(message);
                }
                else if (message.Type == HostMessageType.Menu)
                {
                    Send(new HostMessage(HostMessageType.Done, message.Id, Error: "The host has already run a command."));
                }
            }
            else
            {
                _runner.Pump();
            }

            if (retired)
            {
                if (_runner.HasWindows())
                {
                    quietSince = null;
                }
                else
                {
                    quietSince ??= Environment.TickCount64;
                    if (Environment.TickCount64 - quietSince >= Linger.TotalMilliseconds)
                    {
                        break;
                    }
                }
            }
            else if (eof)
            {
                break; // the app is gone and nothing of its is running here
            }
        }

        _runner.Shutdown();
        return 0;
    }

    /// <summary>Runs one menu; true when a command ran (the host retires).</summary>
    private bool Serve(HostMessage request)
    {
        var chosen = false;
        bool Withdrawn() => request.Id <= Volatile.Read(ref _cancelledUpTo);
        if (Withdrawn())
        {
            Send(new HostMessage(HostMessageType.Done, request.Id));
            return false;
        }

        try
        {
            var invoked = _runner.ShowMenu(
                request,
                shown: () => Send(new HostMessage(HostMessageType.Shown, request.Id)),
                chosen: () =>
                {
                    chosen = true;
                    Send(new HostMessage(HostMessageType.Chosen, request.Id));
                },
                Withdrawn);
            Send(new HostMessage(HostMessageType.Done, request.Id));
            return invoked || chosen;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Shell menu failed for {Paths}", request.Paths);
            Send(new HostMessage(HostMessageType.Done, request.Id, Error: ex.Message));
            return chosen;
        }
    }

    private void ReadRequests()
    {
        try
        {
            while (_in.ReadLine() is { } line)
            {
                var message = HostLines.Read(line);
                if (message is null)
                {
                    continue;
                }

                if (message.Type == HostMessageType.Cancel)
                {
                    RaiseCancelledUpTo(message.Id);
                    _runner.Cancel(); // the main thread is inside the menu: only this thread can reach it
                }
                else
                {
                    _requests.Add(message);
                }
            }
        }
        catch (IOException)
        {
            // the pipe broke: the same as the app closing it
        }

        RaiseCancelledUpTo(int.MaxValue);
        _runner.Cancel(); // the app is gone: a menu still up has no one to answer to
        _requests.Add(null);
    }

    private void RaiseCancelledUpTo(int id)
    {
        int seen;
        while ((seen = Volatile.Read(ref _cancelledUpTo)) < id && Interlocked.CompareExchange(ref _cancelledUpTo, id, seen) != seen)
        {
        }
    }

    private void Send(HostMessage message)
    {
        lock (_send)
        {
            try
            {
                _out.WriteLine(HostLines.Write(message));
                _out.Flush();
            }
            catch (IOException)
            {
                // the app is gone; the reader thread sees the end of the pipe too
            }
        }
    }
}
