using AwesomeAssertions;
using PlainCommander.Core.FileSystem;
using PlainCommander.Core.Model;
using PlainCommander.Core.Settings;
using Xunit;

namespace PlainCommander.Presentation.Tests;

/// <summary>Both panels on one drive show the same free space, and it is read again without a reload.</summary>
public sealed class DriveSpaceTests : IDisposable
{
    private readonly TempTree _tree = new();
    private readonly ShrinkingDisk _disk = new();
    private readonly MainViewModel _vm;

    public DriveSpaceTests()
    {
        _vm = new MainViewModel(_disk, new RecordingLauncher(), new SettingsStore(Path.Combine(_tree.Root, "s", "settings.json")), new FakeDialogs(), new NoPrompts(), new FakeBin());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _tree.Dispose();
    }

    [Fact]
    public async Task Regression_two_panels_on_one_drive_show_the_same_free_space()
    {
        // One panel read the drive after other programs had freed space, the other kept the reading from when it
        // last loaded: C: showed "147 GB free" on the left and "144 GB free" on the right.
        await _vm.Left.NavigateAsync(_tree.Dir("a"));
        await _vm.Right.NavigateAsync(_tree.Dir("b"));
        _disk.Free = 1_000_000;

        await _vm.Left.RefreshAsync();

        _vm.Left.CurrentDrive!.FreeBytes.Should().Be(1_000_000);
        _vm.Right.CurrentDrive!.FreeBytes.Should().Be(1_000_000);
        _vm.Right.DriveFreeText.Should().Be(_vm.Left.DriveFreeText);
    }

    [Fact]
    public async Task Free_space_is_read_again_without_reloading_the_folder()
    {
        await _vm.Left.NavigateAsync(_tree.Dir("a"));
        await _vm.Right.NavigateAsync(_tree.Dir("b"));
        var listings = _disk.Listings;
        _disk.Free = 2_000_000;

        await _vm.RefreshDriveSpaceAsync();

        _vm.Left.CurrentDrive!.FreeBytes.Should().Be(2_000_000);
        _vm.Right.CurrentDrive!.FreeBytes.Should().Be(2_000_000);
        _disk.Listings.Should().Be(listings, "only the drive is read, not the folders");
    }

    [Fact]
    public void A_reading_of_another_drive_is_ignored()
    {
        var panel = _vm.Left;
        var before = panel.CurrentDrive;

        panel.ShareDriveState(new DriveEntry(@"Q:\", "Other", DriveType.Fixed, 100, 1, true));

        panel.CurrentDrive.Should().Be(before);
    }

    /// <summary>The real disk, with the free space of its drives set by the test.</summary>
    private sealed class ShrinkingDisk : IFileSystem
    {
        private readonly LocalFileSystem _inner = new();

        public long? Free { get; set; }

        public int Listings { get; private set; }

        public IAsyncEnumerable<FileEntry> ListAsync(string path, bool includeHidden, CancellationToken cancellationToken = default)
        {
            Listings++;
            return _inner.ListAsync(path, includeHidden, cancellationToken);
        }

        public IReadOnlyList<DriveEntry> GetDrives() => [.. _inner.GetDrives().Select(Adjust)];

        public DriveEntry? GetDrive(string root) => _inner.GetDrive(root) is { } drive ? Adjust(drive) : null;

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string? GetParent(string path) => _inner.GetParent(path);

        public IDisposable? Watch(string path, Action onChanged) => null;

        private DriveEntry Adjust(DriveEntry drive) => Free is { } free && drive.IsReady ? drive with { FreeBytes = free } : drive;
    }
}
