using PlainCommander.Core.FileSystem;

namespace PlainCommander.Core.Operations;

/// <summary>
/// The "came from the internet" mark Windows keeps in the Zone.Identifier stream; SmartScreen and Office's Protected
/// View act on it. What comes out of a marked archive gets the archive's zone, as Explorer does it: without that, packing a
/// program would be enough to take the warning away. Only the zone is carried, not the addresses the stream may also hold.
/// </summary>
internal static class WebMark
{
    private const string StreamName = ":Zone.Identifier";
    private const int InternetZone = 3;
    private const int MaxLength = 1 << 16;

    /// <summary>The zone of a file from the internet (3) or a restricted site (4); null for any other file, and off Windows.</summary>
    public static int? Of(string file)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(ExactPath.Native(file) + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[MaxLength];
            var text = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split('=', 2);
                if (parts.Length == 2 && parts[0].Trim().Equals("ZoneId", StringComparison.OrdinalIgnoreCase))
                {
                    return int.TryParse(parts[1].Trim(), out var zone) && zone >= InternetZone ? zone : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // no mark, or a file system without streams
        }

        return null;
    }

    /// <summary>Marks a file; nothing for a null zone or a volume without streams. The file's time stays as it was.</summary>
    public static void Put(string file, int? zone)
    {
        if (zone is null || !OperatingSystem.IsWindows() || !NativeFile.SupportsStreams(file))
        {
            return;
        }

        try
        {
            var native = ExactPath.Native(file);
            var modified = File.GetLastWriteTimeUtc(native);
            File.WriteAllText(native + StreamName, $"[ZoneTransfer]\r\nZoneId={zone}\r\n");
            File.SetLastWriteTimeUtc(native, modified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Cannot mark {File} as coming from the internet", file);
        }
    }

    /// <summary>Marks every file below a folder this program has just written.</summary>
    public static void PutBelow(string folder, int? zone)
    {
        if (zone is null)
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None }))
        {
            Put(file, zone);
        }
    }
}
