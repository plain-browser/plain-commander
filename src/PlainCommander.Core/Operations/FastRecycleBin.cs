using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Security.Cryptography;
using PlainCommander.Core.FileSystem;
using PlainCommander.Core.Undo;

namespace PlainCommander.Core.Operations;

/// <summary>A drive's Recycle Bin folder for this user, when the fast path may write into it.</summary>
/// <param name="Folder">"X:\$Recycle.Bin\&lt;user SID&gt;".</param>
/// <param name="MaxBytes">How much the bin may hold on this drive, as its settings say.</param>
public sealed record BinFolder(string Folder, long MaxBytes);

/// <summary>What the fast Recycle Bin has to ask the system. <see cref="WindowsBinPlaces"/> is the real one.</summary>
public interface IBinPlaces
{
    /// <summary>
    /// The bin of <paramref name="path"/>'s drive, or null when the fast path must leave the drive to the shell: not a
    /// local NTFS drive, no bin folder of this user's yet, a bin that deletes right away or one Group Policy governs.
    /// </summary>
    BinFolder? BinOf(string path);

    /// <summary>True when a sync client (OneDrive and the like) manages the path: moving it out would download it.</summary>
    bool IsSynced(string path);

    /// <summary>Tells Explorer and the bin's icon that the item left <paramref name="original"/> for <paramref name="binned"/>.</summary>
    void Moved(string original, string binned, bool folder);
}

/// <summary>
/// Sends items to the Recycle Bin by doing what Windows does underneath, when that is safe: on the same drive an item
/// only has to be renamed to "X:\$Recycle.Bin\&lt;SID&gt;\$Rxxxxxx.ext", with a small "$Ixxxxxx.ext" record beside it
/// saying where it came from. The shell engine instead visits every file (and the antivirus scans each one), which
/// takes tens of seconds for a folder of many small files; the rename takes a moment.
/// <para>
/// Everything the fast path is not sure about goes to the shell as before: other drives, names the shell spells
/// differently, links, synced and cloud-only items, a bin that would overflow (the shell makes room or asks), a bin
/// holding records of another layout, and any rename the system refuses (a file in use, say). Nothing is half done:
/// the record is written first and removed again when the rename fails.
/// </para>
/// </summary>
public sealed class FastRecycleBin : IRecycleBin
{
    private const string NameAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static readonly FileAttributes CloudOrLink = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x00040000 // RECALL_ON_OPEN
        | (FileAttributes)0x00400000; // RECALL_ON_DATA_ACCESS

    private readonly IRecycleBin _shell;
    private readonly IBinPlaces _places;
    private readonly Func<DateTime> _clock;

    public FastRecycleBin(IRecycleBin shell, IBinPlaces places, Func<DateTime>? utcNow = null)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _places = places ?? throw new ArgumentNullException(nameof(places));
        _clock = utcNow ?? (static () => DateTime.UtcNow);
    }

    public async Task RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var rest = await Task.Run(() => RecycleFast(paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (rest.Count > 0)
        {
            await _shell.RecycleAsync(rest, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Moves what it safely can and returns the rest, in the order given, for the shell.</summary>
    private List<string> RecycleFast(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var rest = new List<string>();
        var bins = new Dictionary<string, Bin?>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryRecycle(path, bins))
            {
                rest.Add(path);
            }
        }

        return rest;
    }

    private bool TryRecycle(string path, Dictionary<string, Bin?> bins)
    {
        try
        {
            var original = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (ExactPath.Native(original) != original || Path.GetPathRoot(original) is not { Length: > 0 } root
                || original.Length <= root.Length || original.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!bins.TryGetValue(root, out var bin))
            {
                bin = Open(_places.BinOf(original));
                bins[root] = bin;
            }

            if (bin is null || _places.IsSynced(original) || Measure(original) is not { } item
                || bin.Used + item.Bytes > bin.Place.MaxBytes || !SameVolume(original, bin.Place.Folder))
            {
                return false;
            }

            if (Move(original, item, bin.Place.Folder) is not { } binned)
            {
                return false;
            }

            bin.Used += item.Bytes;
            _places.Moved(original, binned, item.Folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false; // the shell gets it, and reports whatever is really wrong
        }
    }

    /// <summary>Writes the record, then renames the item next to it; returns the item's new path, or null when it stayed.</summary>
    private string? Move(string original, Measured item, string binFolder)
    {
        var extension = Path.GetExtension(original);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = RandomId() + extension;
            var info = Path.Combine(binFolder, "$I" + id);
            var binned = Path.Combine(binFolder, "$R" + id);
            if (File.Exists(binned) || Directory.Exists(binned))
            {
                continue;
            }

            try
            {
                using var stream = new FileStream(info, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(BinRecord.Write(original, item.Bytes, _clock()));
            }
            catch (IOException) when (File.Exists(info))
            {
                continue; // that name is taken: draw another
            }

            try
            {
                if (item.Folder)
                {
                    Directory.Move(original, binned);
                }
                else
                {
                    File.Move(original, binned); // same volume (checked), so a rename, never a copy
                }

                return binned;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                File.Delete(info);
                return null;
            }
        }

        return null;
    }

    private static string RandomId() => RandomNumberGenerator.GetString(NameAlphabet, 6);

    /// <summary>
    /// What the bin already holds, summed from its records. Null when a record is of another layout (Windows 8.1 and
    /// older wrote version 1): such a bin is left to the shell rather than mixed.
    /// </summary>
    private static Bin? Open(BinFolder? place)
    {
        if (place is null)
        {
            return null;
        }

        long used = 0;
        Span<byte> head = stackalloc byte[16];
        foreach (var info in Directory.EnumerateFiles(place.Folder, "$I*"))
        {
            using var stream = new FileStream(info, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadAtLeast(head, 16, throwOnEndOfStream: false) < 16
                || BinaryPrimitives.ReadInt64LittleEndian(head) != BinRecord.Version)
            {
                return null;
            }

            used += Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(head[8..]));
        }

        return new Bin(place) { Used = used };
    }

    /// <summary>
    /// The item's size from directory listings alone (no file is opened, so nothing is scanned or downloaded), or null
    /// when it holds anything the fast path leaves alone: a link or junction, a cloud-only file, an unreadable folder.
    /// </summary>
    private static Measured? Measure(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & CloudOrLink) != 0)
        {
            return null;
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            return new Measured(new FileInfo(path).Length, Folder: false);
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
        };
        long bytes = 0;
        var refused = false;
        var entries = new FileSystemEnumerable<long>(path, (ref FileSystemEntry e) =>
        {
            if ((e.Attributes & CloudOrLink) != 0)
            {
                refused = true;
            }

            return e.IsDirectory ? 0 : e.Length;
        }, options)
        {
            // never step into a link: it is refused above, and its target is not the item's to measure
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        foreach (var length in entries)
        {
            if (refused)
            {
                return null;
            }

            bytes += length;
        }

        return refused ? null : new Measured(bytes, Folder: true);
    }

    /// <summary>A rename never crosses volumes; a folder with another volume mounted in it would otherwise be copied.</summary>
    private static bool SameVolume(string path, string binFolder) =>
        NativeFile.Identity(path) is { } item && NativeFile.Identity(binFolder) is { } bin && item.Volume == bin.Volume;

    private sealed record Measured(long Bytes, bool Folder);

    private sealed class Bin(BinFolder place)
    {
        public BinFolder Place { get; } = place;

        public long Used { get; set; }
    }
}
