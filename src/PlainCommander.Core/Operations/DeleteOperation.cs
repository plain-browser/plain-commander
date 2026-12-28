using PlainCommander.Core.FileSystem;
namespace PlainCommander.Core.Operations;

/// <summary>
/// Permanent delete (Shift+Del). Removes content before folders, clears read-only, and removes links
/// themselves without ever touching what they point to.
/// </summary>
public sealed class DeleteOperation : IOperation, IElevatable
{
    private readonly IReadOnlyList<string> _sources;
    private readonly int _parallelism;

    /// <param name="parallelism">Files deleted at once; 1 = one after another (spinning disks).</param>
    public DeleteOperation(IReadOnlyList<string> sources, int parallelism = TransferOperation.DefaultParallelism)
    {
        _parallelism = Math.Clamp(parallelism, 1, 64);
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
    }

    public OperationKind Kind => OperationKind.Delete;

    public Elevation.ElevatedJob ElevatedJob => new(Elevation.ElevatedJobKind.Delete, _sources, Parallelism: _parallelism);

    public Task<OperationResult> RunAsync(OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var runner = new StepRunner(context);
        return Task.Run(() => StepRunner.GuardAsync(runner, () => RunCoreAsync(context, runner)));
    }

    private async Task RunCoreAsync(OperationContext context, StepRunner runner)
    {
        var plans = new List<(string Root, List<PlannedItem> Items)>();
        foreach (var source in _sources)
        {
            var full = ExactPath.Native(Path.TrimEndingDirectorySeparator(ExactPath.Full(source)));
            List<PlannedItem>? items = null;
            await runner.Run(full, () => items = TreeScanner.Scan(full, followLinks: false, runner.Token)).ConfigureAwait(false);
            if (items is not null)
            {
                plans.Add((full, items));
            }
        }

        var tracker = new ProgressTracker(context.Progress, plans.Sum(p => p.Items.Count), plans.Sum(p => p.Items.Count));
        foreach (var (root, items) in plans)
        {
            var keep = new HashSet<string>(TreeScanner.PathComparer);

            void Keep(string source)
            {
                lock (keep)
                {
                    for (var p = Path.GetDirectoryName(source); p is not null && PathRules.IsInside(p, root); p = Path.GetDirectoryName(p))
                    {
                        keep.Add(ExactPath.Display(p)); // children may carry \\?\ where their folder does not
                    }
                }
            }

            // Files first, by a few workers, each in another folder; then the emptied folders, deepest first.
            await using (var pool = new WorkerPool<PlannedItem>(
                _parallelism,
                async item =>
                {
                    if (await DeleteOneAsync(runner, item).ConfigureAwait(false))
                    {
                        runner.AddDone();
                    }
                    else
                    {
                        Keep(item.Source);
                    }

                    tracker.CompleteSmallItem(item.Source, 1);
                },
                runner.Token))
            {
                foreach (var item in FolderSpread.Order(items.Where(static i => !i.IsDirectory), static i => Path.GetDirectoryName(i.Source) ?? string.Empty, _parallelism))
                {
                    await pool.AddAsync(item).ConfigureAwait(false);
                }

                await pool.CompleteAsync().ConfigureAwait(false);
            }

            foreach (var item in Enumerable.Reverse(items).Where(static i => i.IsDirectory))
            {
                // something inside could not be deleted: the folder stays without a second error
                if (!keep.Contains(ExactPath.Display(item.Source)))
                {
                    if (await DeleteOneAsync(runner, item).ConfigureAwait(false))
                    {
                        runner.AddDone();
                    }
                    else
                    {
                        Keep(item.Source);
                    }
                }

                tracker.CompleteSmallItem(item.Source, 1);
            }
        }

        tracker.Report(force: true);
    }

    private static Task<bool> DeleteOneAsync(StepRunner runner, PlannedItem item) => runner.Run(item.Source, () =>
    {
        if (item.ScanError is not null && !item.IsLink)
        {
            throw item.ScanError;
        }

        if (item.IsDirectory)
        {
            RemoveReadOnly(item.Source, directory: true);
            PathRules.RemoveDirectory(item.Source); // a link is removed, its target is not entered
        }
        else
        {
            RemoveReadOnly(item.Source, directory: false);
            File.Delete(item.Source);
        }
    });

    private static void RemoveReadOnly(string path, bool directory)
    {
        var info = directory ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            info.Attributes &= ~FileAttributes.ReadOnly;
        }
    }
}
