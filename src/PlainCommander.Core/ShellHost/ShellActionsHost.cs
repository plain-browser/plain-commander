using System.ComponentModel;
using System.Text.Json;
using Serilog;

namespace PlainCommander.Core.ShellHost;

public enum ActionKind
{
    /// <summary>Enter on a file: the shell opens it with its program.</summary>
    Open,

    /// <summary>F8/Del: the shell's own Recycle Bin engine.</summary>
    Recycle,
}

/// <param name="Id">The request a reply belongs to.</param>
/// <param name="Path">Open: the file.</param>
/// <param name="Folder">Open: the program's working folder.</param>
/// <param name="Paths">Recycle: what to recycle.</param>
/// <param name="Owner">Recycle: the app's window, the parent of any question the shell asks.</param>
public sealed record ActionRequest(int Id, ActionKind Kind, string? Path = null, string? Folder = null, IReadOnlyList<string>? Paths = null, long Owner = 0);

public enum ActionError
{
    None,

    /// <summary>A <see cref="Win32Exception"/>: no program for the file, access denied, the user said no to UAC.</summary>
    Win32,

    /// <summary>An <see cref="IOException"/>: what the shell reported, or the user aborted.</summary>
    IO,

    /// <summary>Anything else; shown as an <see cref="InvalidOperationException"/>.</summary>
    Other,
}

public sealed record ActionReply(int Id, ActionError Error = ActionError.None, string? Message = null, int Code = 0)
{
    /// <summary>The exception the host's one was, as the caller would have got it in process; null for success.</summary>
    public Exception? ToException() => Error switch
    {
        ActionError.None => null,
        ActionError.Win32 => new Win32Exception(Code, Message ?? string.Empty),
        ActionError.IO => new IOException(Message),
        _ => new InvalidOperationException(Message),
    };
}

/// <summary>What the host does for the app. The app's implementation is the shell itself.</summary>
public interface IShellActions
{
    void Open(string path, string folder);

    void Recycle(IReadOnlyList<string> paths, nint owner);
}

public static class ActionLines
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Write(ActionRequest request) => JsonSerializer.Serialize(request, Json);

    public static string Write(ActionReply reply) => JsonSerializer.Serialize(reply, Json);

    public static ActionRequest? ReadRequest(string line) => Read<ActionRequest>(line);

    public static ActionReply? ReadReply(string line) => Read<ActionReply>(line);

    private static T? Read<T>(string line)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > HostLines.MaxLine)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// <c>--actions-host</c>: the shell opens files and recycles them here, not in the app, so that the handlers it loads
/// (file type handlers, security scanners, delete extensions) cannot take the app down. Every request runs on a thread
/// of its own (a Recycle Bin question waits for the user, and an Open must not wait behind it). Ends when the app
/// closes the pipe, after the requests in flight (up to <see cref="Linger"/>): a recycle the user started finishes.
/// </summary>
public sealed class ActionsHostServer(TextReader input, TextWriter output, IShellActions actions)
{
    private readonly Lock _send = new();

    public TimeSpan Linger { get; init; } = TimeSpan.FromMinutes(2);

    public int Run()
    {
        using var running = new CountdownEvent(1);
        try
        {
            while (input.ReadLine() is { } line)
            {
                if (ActionLines.ReadRequest(line) is not { } request)
                {
                    continue;
                }

                running.AddCount();
                new Thread(() =>
                {
                    try
                    {
                        Send(Do(request));
                    }
                    finally
                    {
                        running.Signal();
                    }
                })
                { IsBackground = true, Name = "Shell action" }.Start();
            }
        }
        catch (IOException)
        {
            // the pipe broke: the same as the app closing it
        }

        running.Signal();
        running.Wait(Linger);
        return 0;
    }

    private ActionReply Do(ActionRequest request)
    {
        try
        {
            switch (request.Kind)
            {
                case ActionKind.Open:
                    actions.Open(request.Path ?? string.Empty, request.Folder ?? string.Empty);
                    break;
                case ActionKind.Recycle:
                    actions.Recycle(request.Paths ?? [], (nint)request.Owner);
                    break;
            }

            return new ActionReply(request.Id);
        }
        catch (Win32Exception ex)
        {
            return new ActionReply(request.Id, ActionError.Win32, ex.Message, ex.NativeErrorCode);
        }
        catch (IOException ex)
        {
            return new ActionReply(request.Id, ActionError.IO, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Shell action {Kind} failed", request.Kind);
            return new ActionReply(request.Id, ActionError.Other, ex.Message);
        }
    }

    private void Send(ActionReply reply)
    {
        var line = ActionLines.Write(reply);
        lock (_send)
        {
            try
            {
                output.WriteLine(line);
                output.Flush();
            }
            catch (IOException)
            {
                // the app is gone
            }
        }
    }
}
