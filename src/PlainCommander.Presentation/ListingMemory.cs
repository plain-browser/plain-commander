using System.Collections.Concurrent;
using PlainCommander.Core.Model;

namespace PlainCommander.Presentation;

/// <summary>
/// The last listing of each network folder opened in this session, shared by both panels. When its server stops
/// answering the panel shows this instead of an error, marked with the time it was read.
/// </summary>
internal sealed class ListingMemory
{
    public static ListingMemory Shared { get; } = new();

    private readonly ConcurrentDictionary<string, (FileEntry[] Entries, DateTime At)> _listings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders remembered at most; past this the oldest go.</summary>
    public int Capacity { get; init; } = 256;

    public void Keep(string path, FileEntry[] entries, DateTime at)
    {
        _listings[path] = (entries, at);
        if (_listings.Count > Capacity)
        {
            foreach (var old in _listings.OrderBy(static p => p.Value.At).Take(_listings.Count - Capacity).ToList())
            {
                _listings.TryRemove(old.Key, out _);
            }
        }
    }

    public (FileEntry[] Entries, DateTime At)? Recall(string path) => _listings.TryGetValue(path, out var last) ? last : null;
}
