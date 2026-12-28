namespace PlainCommander.Core.Operations;

/// <summary>
/// The order in which files are handed to parallel workers. Creating or deleting files in one folder is serialized by
/// the file system, so workers that all stand in the same folder wait for each other. Here files come alternately from
/// a few folders at a time (one per worker); a folder is finished before a new one is opened, which keeps reads local.
/// </summary>
internal static class FolderSpread
{
    public static IEnumerable<T> Order<T>(IEnumerable<T> files, Func<T, string> folderOf, int workers)
    {
        var waiting = new Queue<Queue<T>>(files.GroupBy(folderOf, TreeScanner.PathComparer).Select(static g => new Queue<T>(g)));
        var open = new List<Queue<T>>();
        while (true)
        {
            while (open.Count < workers && waiting.TryDequeue(out var next))
            {
                open.Add(next);
            }

            if (open.Count == 0)
            {
                yield break;
            }

            for (var i = 0; i < open.Count; i++)
            {
                yield return open[i].Dequeue();
            }

            open.RemoveAll(static q => q.Count == 0);
        }
    }
}
