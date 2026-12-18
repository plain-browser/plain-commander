using System.Text.Json;
using PlainCommander.Core.Details;
using Serilog;

namespace PlainCommander.Core.ShellHost;

/// <summary>A file whose properties are wanted. The host answers every request with a <see cref="DetailsReply"/> of the same id.</summary>
public sealed record DetailsRequest(int Id, string Path);

/// <param name="Details">What the host found; null when it could not read the file.</param>
public sealed record DetailsReply(int Id, FileDetails? Details);

/// <summary>Reads and writes the details host's lines (the same one-object-per-line transport as the menu host).</summary>
public static class DetailsLines
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Write(DetailsRequest request) => JsonSerializer.Serialize(request, Json);

    public static string Write(DetailsReply reply) => JsonSerializer.Serialize(reply, Json);

    public static DetailsRequest? ReadRequest(string line) => Read<DetailsRequest>(line);

    public static DetailsReply? ReadReply(string line) => Read<DetailsReply>(line);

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
/// <c>--details-host</c>: reads the properties of files (the handlers Windows has installed for photos, recordings and
/// programs run here, not in the app: a codec that crashes or hangs takes only this process down). Requests are read
/// on one thread and answered by up to <see cref="Parallelism"/> at once, since the handlers mostly wait for the disk.
/// Ends when the app closes the pipe.
/// </summary>
public sealed class DetailsHostServer(TextReader input, TextWriter output, IFileDetailsProvider provider)
{
    private readonly Lock _send = new();

    public int Parallelism { get; init; } = 8;

    public int Run()
    {
        using var slots = new SemaphoreSlim(Parallelism);
        var running = new CountdownEvent(1);
        try
        {
            while (input.ReadLine() is { } line)
            {
                if (DetailsLines.ReadRequest(line) is not { } request)
                {
                    continue;
                }

                slots.Wait();
                running.AddCount();
                _ = Task.Run(() =>
                {
                    try
                    {
                        Reply(request);
                    }
                    finally
                    {
                        slots.Release();
                        running.Signal();
                    }
                });
            }
        }
        catch (IOException)
        {
            // the pipe broke: the same as the app closing it
        }

        running.Signal();
        running.Wait(TimeSpan.FromSeconds(5)); // answers in flight; nobody is waiting for them any more, so not for long
        running.Dispose();
        return 0;
    }

    private void Reply(DetailsRequest request)
    {
        FileDetails? details = null;
        try
        {
            details = provider.Read(request.Path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Debug(ex, "Properties of {Path} failed", request.Path);
        }

        var line = DetailsLines.Write(new DetailsReply(request.Id, details));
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
