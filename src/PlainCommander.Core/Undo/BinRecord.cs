using System.Buffers.Binary;
using System.Text;

namespace PlainCommander.Core.Undo;

/// <summary>The "$I" record beside each item in a Recycle Bin folder: where the item came from and when it went.</summary>
public static class BinRecord
{
    /// <summary>The layout of Windows 10 and later, the one written here.</summary>
    public const long Version = 2;

    /// <summary>A "$I" record, layout 2: version, size, deletion time (FILETIME), path length with its NUL, the path.</summary>
    public static byte[] Write(string originalPath, long bytes, DateTime deletedUtc)
    {
        var chars = originalPath.Length + 1;
        var record = new byte[28 + (chars * 2)];
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(0), Version);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8), bytes);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), deletedUtc.ToFileTimeUtc());
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(24), chars);
        Encoding.Unicode.GetBytes(originalPath, record.AsSpan(28));
        return record; // the last two bytes stay zero: the NUL
    }

    /// <summary>
    /// "$I" layout: version (8 bytes; 1 = Vista–8.1, 2 = Windows 10+), size (8), deletion time as FILETIME (8), then
    /// the path: version 1 a fixed 260-character field, version 2 a character count (4) and the characters.
    /// </summary>
    public static (string Path, DateTime DeletedUtc)? Read(string infoFile)
    {
        try
        {
            var bytes = File.ReadAllBytes(infoFile);
            if (bytes.Length < 24)
            {
                return null;
            }

            var version = BitConverter.ToInt64(bytes, 0);
            var deleted = DateTime.FromFileTimeUtc(BitConverter.ToInt64(bytes, 16));
            string path;
            if (version == 2 && bytes.Length >= 28)
            {
                var chars = BitConverter.ToInt32(bytes, 24);
                path = Encoding.Unicode.GetString(bytes, 28, Math.Min(chars * 2, bytes.Length - 28));
            }
            else if (version == 1)
            {
                path = Encoding.Unicode.GetString(bytes, 24, Math.Min(520, bytes.Length - 24));
            }
            else
            {
                return null;
            }

            return (path.TrimEnd('\0'), deleted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
