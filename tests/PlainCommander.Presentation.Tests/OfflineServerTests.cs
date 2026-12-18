using System.Diagnostics;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using PlainCommander.Core.FileSystem;
using PlainCommander.Core.Model;
using PlainCommander.Core.Network;
using Xunit;

namespace PlainCommander.Presentation.Tests;

public sealed class OfflineServerTests : IDisposable
{
    private readonly ServerDisk _disk = new();
    private readonly RecordingLauncher _launcher = new();
    private readonly PanelViewModel _panel;
    private readonly string _share = @"\\nas-" + Guid.NewGuid().ToString("N")[..6] + @"\media";

    public OfflineServerTests()
    {
        _panel = new PanelViewModel(_disk, _launcher) { ReprobeDelay = TimeSpan.FromMilliseconds(50) };
    }

    /// <summary>The offline note without its time: " · server not answering".</summary>
    private static string OfflineNote => Texts.OfflineSuffix(DateTime.Now).Split(',')[0];

    public void Dispose() => _panel.Dispose();

    [Fact]
    public async Task A_server_found_down_is_reported_at_once_instead_of_after_the_disk_timeout()
    {
        _disk.Reach = ServerReach.Down;
        _disk.Hangs = true;
        var clock = Stopwatch.StartNew();

        (await _panel.NavigateAsync(_share)).Should().BeFalse();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the 10 s disk timeout is not waited for");
        _panel.Status.Should().Be(Texts.ServerOffline(_share));
        _panel.Path.Should().BeEmpty("the panel stays where it was");
    }

    [Fact]
    public async Task A_folder_seen_before_shows_its_last_listing_with_the_time_it_was_read()
    {
        _disk.Names = ["b.mkv", "a.mkv"];
        (await _panel.NavigateAsync(_share)).Should().BeTrue();
        var elsewhere = _share + @"\other";
        _disk.Names = ["x.txt"];
        await _panel.NavigateAsync(elsewhere);

        _disk.Reach = ServerReach.Down;
        _disk.Hangs = true;
        (await _panel.NavigateAsync(_share)).Should().BeTrue();

        _panel.Path.Should().Be(_share);
        _panel.Items.Where(static i => !i.Entry.IsParentLink).Select(static i => i.Name).Should().Equal("a.mkv", "b.mkv");
        _panel.Status.Should().Contain(OfflineNote, "the counts are followed by the offline note");
        _panel.IsFolderGone.Should().BeFalse("a silent server is not a deleted folder: the panel must not wander off");
    }

    [Fact]
    public async Task A_server_that_answers_is_waited_for_as_before()
    {
        _disk.Reach = ServerReach.Up;
        _disk.Delay = TimeSpan.FromMilliseconds(300);
        _disk.Names = ["slow.txt"];

        (await _panel.NavigateAsync(_share)).Should().BeTrue();

        _panel.Items.Select(static i => i.Name).Should().Contain("slow.txt");
        _panel.Status.Should().NotContain(OfflineNote);
    }

    [Fact]
    public async Task A_server_that_goes_away_while_a_listing_hangs_is_noticed_by_asking_again()
    {
        _disk.Names = ["a.mkv"];
        await _panel.NavigateAsync(_share);
        _disk.Hangs = true;
        var clock = Stopwatch.StartNew();

        var refreshing = _panel.RefreshAsync();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        _disk.Reach = ServerReach.Down;
        await refreshing;

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        _panel.Status.Should().Contain(OfflineNote);
        _disk.Asked.Should().BeGreaterThan(2, "the server is asked again while the listing waits");
    }

    [Fact]
    public async Task A_file_on_a_server_that_is_down_is_not_opened()
    {
        _disk.Names = ["film.mkv"];
        await _panel.NavigateAsync(_share);
        _disk.Reach = ServerReach.Down;

        await _panel.OpenAsync(_panel.Items.Single(static i => i.Name == "film.mkv"));

        _launcher.Opened.Should().BeEmpty("the shell would freeze the window until Windows gave up");
        _panel.Status.Should().Be(Texts.ServerOffline(_share + @"\film.mkv"));
    }

    [Fact]
    public async Task A_file_on_a_server_that_answers_is_opened()
    {
        _disk.Names = ["film.mkv"];
        await _panel.NavigateAsync(_share);

        await _panel.OpenAsync(_panel.Items.Single(static i => i.Name == "film.mkv"));

        _launcher.Opened.Should().Equal(_share + @"\film.mkv");
    }

    [Fact]
    public async Task Starting_on_a_folder_of_a_sleeping_server_goes_to_the_fallback_at_once()
    {
        _disk.Reach = ServerReach.Down;
        _disk.Hangs = true;
        _disk.ExistsHangs = true;
        var home = Directory.CreateTempSubdirectory("pc-offline-home-").FullName;
        try
        {
            var clock = Stopwatch.StartNew();
            await _panel.NavigateWithFallbackAsync(_share + @"\deep\folder", home);

            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "no 10 s wait on whether the folder exists");
            _panel.Path.Should().Be(home);
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public async Task Starting_on_a_remembered_folder_of_a_sleeping_server_shows_its_last_listing()
    {
        _disk.Names = ["a.mkv"];
        await _panel.NavigateAsync(_share);
        await _panel.NavigateAsync(Path.GetTempPath());
        _disk.Reach = ServerReach.Down;
        _disk.Hangs = true;
        _disk.ExistsHangs = true;

        await _panel.NavigateWithFallbackAsync(_share, Path.GetTempPath());

        _panel.Path.Should().Be(_share);
        _panel.Status.Should().Contain(OfflineNote);
    }

    [Fact]
    public async Task Local_folders_never_ask_a_server()
    {
        var local = Directory.CreateTempSubdirectory("pc-offline-").FullName;
        try
        {
            _disk.Reach = ServerReach.Down;
            (await _panel.NavigateAsync(local)).Should().BeTrue();
            _disk.Asked.Should().Be(0);
        }
        finally
        {
            Directory.Delete(local, true);
        }
    }

    /// <summary>A share whose listing can be slow or hang until cancelled, and a server answer set by the test.</summary>
    private sealed class ServerDisk : IFileSystem
    {
        private readonly LocalFileSystem _local = new();

        public ServerReach Reach { get; set; } = ServerReach.Up;

        public bool Hangs { get; set; }

        /// <summary>Whether asking if a share folder exists blocks (as it does for a sleeping server).</summary>
        public bool ExistsHangs { get; set; }

        public TimeSpan Delay { get; set; }

        public string[] Names { get; set; } = [];

        public int Asked { get; private set; }

        public async IAsyncEnumerable<FileEntry> ListAsync(string path, bool includeHidden, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                await foreach (var e in _local.ListAsync(path, includeHidden, cancellationToken))
                {
                    yield return e;
                }

                yield break;
            }

            if (Hangs)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await Task.Delay(Delay, cancellationToken);
            foreach (var name in Names)
            {
                yield return new FileEntry { Name = name, FullPath = path + @"\" + name, IsDirectory = false };
            }
        }

        public Task<ServerReach> ReachAsync(string path, CancellationToken cancellationToken = default)
        {
            Asked++;
            return Task.FromResult(Reach);
        }

        public IReadOnlyList<DriveEntry> GetDrives() => _local.GetDrives();

        public DriveEntry? GetDrive(string root) => root.StartsWith(@"\\", StringComparison.Ordinal) ? null : _local.GetDrive(root);

        public bool DirectoryExists(string path)
        {
            if (!path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return _local.DirectoryExists(path);
            }

            if (ExistsHangs)
            {
                Thread.Sleep(TimeSpan.FromSeconds(10)); // what DiskTimeout.Run would wait for
            }

            return true;
        }

        public string? GetParent(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? null : _local.GetParent(path);

        public IDisposable? Watch(string path, Action onChanged) => null;
    }
}
