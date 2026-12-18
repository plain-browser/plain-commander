using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlainCommander.Core.ShellHost;

/// <summary>What crosses stdin and stdout between the app and its shell host. One JSON object per line.</summary>
public enum HostMessageType
{
    // app → host
    /// <summary>Show the Windows menu of these files at a screen point and run what the user picks.</summary>
    Menu,

    /// <summary>Close the menu that is up (the app is going away, or the request was cancelled).</summary>
    Cancel,

    // host → app
    /// <summary>The host is running and reading requests.</summary>
    Ready,

    /// <summary>The extensions have added their items and the menu is about to appear.</summary>
    Shown,

    /// <summary>The user picked a command: it runs now, in the host, which will not take another menu.</summary>
    Chosen,

    /// <summary>The request is over: the menu was closed, or the command returned, or it failed (<see cref="HostMessage.Error"/>).</summary>
    Done,
}

/// <param name="Id">The request a message belongs to.</param>
/// <param name="Paths">Menu: the files the menu is for.</param>
/// <param name="X">Menu: screen pixels.</param>
/// <param name="Owner">Menu: the app's window, the parent of any window a command opens.</param>
/// <param name="Error">Done: why the menu could not be shown or the command failed.</param>
public sealed record HostMessage(
    HostMessageType Type,
    int Id = 0,
    IReadOnlyList<string>? Paths = null,
    int X = 0,
    int Y = 0,
    long Owner = 0,
    string? Error = null);

/// <summary>Reads and writes <see cref="HostMessage"/> lines.</summary>
public static class HostLines
{
    /// <summary>A message longer than this is refused: nothing legitimate comes near it.</summary>
    public const int MaxLine = 4 << 20;

    /// <summary>UTF-8 without a byte order mark, which the other side's reader would take for part of the first line.</summary>
    public static readonly Encoding Utf8 = new UTF8Encoding(false);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Write(HostMessage message) => JsonSerializer.Serialize(message, Json);

    /// <summary>The message on a line, or null when the line is empty, too long or not a message.</summary>
    public static HostMessage? Read(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxLine)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HostMessage>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
