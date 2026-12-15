using System.Buffers.Binary;
using AwesomeAssertions;
using PlainCommander.Core.Operations;
using PlainCommander.Core.Undo;
using Xunit;

namespace PlainCommander.Core.Tests.Operations;

public sealed class FastRecycleBinTests : IDisposable
{
    private static readonly DateTime When = new(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc);

    private readonly Sandbox _s = new();
    private readonly ShellBin _shell = new();
    private readonly Places _places;

    public FastRecycleBinTests()
    {
        _places = new Places(new BinFolder(_s.Dir("bin"), 1024 * 1024));
    }

    public void Dispose() => _s.Dispose();

    private Task RecycleAsync(params string[] paths) =>
        new FastRecycleBin(_shell, _places, () => When).RecycleAsync(paths, CancellationToken.None);

    private string[] Binned(string prefix) =>
        Directory.EnumerateFileSystemEntries(_s.P("bin"), prefix + "*").Select(Path.GetFileName).ToArray()!;

    [Fact]
    public async Task A_file_is_renamed_into_the_bin_with_a_record_Windows_can_read()
    {
        var file = Path.GetFullPath(_s.File("work/report.txt", "twelve bytes"));

        await RecycleAsync(file);

        File.Exists(file).Should().BeFalse();
        _shell.Recycled.Should().BeEmpty("the shell was not needed");
        var item = Binned("$R").Should().ContainSingle().Subject;
        item.Should().MatchRegex(@"^\$R[A-Z0-9]{6}\.txt$");
        File.ReadAllText(_s.P("bin", item)).Should().Be("twelve bytes");

        var info = _s.P("bin", "$I" + item[2..]);
        BinRecord.Read(info).Should().Be((file, When), "Explorer and Ctrl+Z read the same record");
        var bytes = File.ReadAllBytes(info);
        BinaryPrimitives.ReadInt64LittleEndian(bytes).Should().Be(2);
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)).Should().Be(12);
        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)).Should().Be(file.Length + 1, "the length counts the NUL");
        bytes.Should().HaveCount(28 + ((file.Length + 1) * 2));
        _places.Moved.Should().Equal((file, _s.P("bin", item), false));
    }

    [Fact]
    public async Task A_folder_goes_whole_and_its_record_holds_the_size_of_its_files()
    {
        _s.File("photos.2026/a.jpg", "aaaa");
        _s.File("photos.2026/deep/b.jpg", "bbbbbb");

        await RecycleAsync(_s.P("photos.2026"));

        Directory.Exists(_s.P("photos.2026")).Should().BeFalse();
        var item = Binned("$R").Should().ContainSingle().Subject;
        item.Should().EndWith(".2026", "Windows keeps a folder's extension too");
        File.ReadAllText(_s.P("bin", item, "deep", "b.jpg")).Should().Be("bbbbbb");
        var bytes = File.ReadAllBytes(_s.P("bin", "$I" + item[2..]));
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)).Should().Be(10);
    }

    [Fact]
    public async Task A_drive_the_system_does_not_offer_goes_to_the_shell()
    {
        _places.Bin = null;
        var file = _s.File("a.txt");

        await RecycleAsync(file);

        _shell.Recycled.Should().Equal(file);
        Binned("$").Should().BeEmpty();
    }

    [Fact]
    public async Task Synced_items_go_to_the_shell_and_the_others_still_go_fast()
    {
        var synced = Path.GetFullPath(_s.File("OneDrive/doc.txt"));
        var local = _s.File("local.txt");
        _places.Synced.Add(synced);

        await RecycleAsync(synced, local);

        _shell.Recycled.Should().Equal(synced);
        File.Exists(local).Should().BeFalse();
        Binned("$R").Should().ContainSingle();
    }

    [Fact]
    public async Task What_would_overflow_the_bin_is_left_to_the_shell_to_make_room_or_ask()
    {
        _places.Bin = new BinFolder(_s.P("bin"), 10);
        File.WriteAllBytes(_s.P("bin", "$IOLD001.txt"), BinRecord.Write(_s.P("old.txt"), 6, When));
        var small = _s.File("small.txt", "1234");
        var big = _s.File("big.txt", "12345");

        await RecycleAsync(small, big);

        File.Exists(small).Should().BeFalse("6 + 4 fits in 10");
        _shell.Recycled.Should().Equal(big);
    }

    [Fact]
    public async Task A_bin_with_records_of_the_old_layout_is_not_mixed_with_the_new()
    {
        var old = BinRecord.Write(_s.P("old.txt"), 1, When);
        old[0] = 1;
        File.WriteAllBytes(_s.P("bin", "$IOLD001.txt"), old);
        var file = _s.File("a.txt");

        await RecycleAsync(file);

        _shell.Recycled.Should().Equal(file);
    }

    [Fact]
    public async Task Names_the_shell_spells_differently_and_bin_items_themselves_go_to_the_shell()
    {
        var inBin = Path.GetFullPath(_s.File("$Recycle.Bin/S-1-5-21/$RABCDEF.txt"));

        await RecycleAsync(inBin);

        _shell.Recycled.Should().Equal(inBin);
    }

    [Fact]
    public async Task Links_inside_a_folder_send_the_whole_folder_to_the_shell()
    {
        _s.File("target/keep.txt", "keep");
        _s.File("dir/a.txt");
        Directory.CreateSymbolicLink(_s.P("dir", "link"), _s.P("target"));

        await RecycleAsync(_s.P("dir"));

        _shell.Recycled.Should().Equal(_s.P("dir"));
        Directory.Exists(_s.P("dir")).Should().BeTrue();
        Binned("$").Should().BeEmpty("nothing is half done");
    }

    [Fact]
    public async Task A_recycle_operation_remembers_fast_items_for_undo_even_when_the_shell_part_fails()
    {
        var fast = _s.File("fast.txt");
        var slow = Path.GetFullPath(_s.File("OneDrive/slow.txt"));
        _places.Synced.Add(slow);
        _shell.Fails = true;

        var op = new RecycleOperation([fast, slow], new FastRecycleBin(_shell, _places, () => When));
        await Run.Async(op, new ScriptedPrompts(errors: [ErrorChoice.Skip]));

        op.Journal.Actions.Should().ContainSingle(a => a.Kind == UndoKind.Recycled && a.Path == fast);
    }

    private sealed class Places(BinFolder bin) : IBinPlaces
    {
        public BinFolder? Bin { get; set; } = bin;

        public HashSet<string> Synced { get; } = [];

        public List<(string, string, bool)> Moved { get; } = [];

        public BinFolder? BinOf(string path) => Bin;

        public bool IsSynced(string path) => Synced.Contains(path);

        void IBinPlaces.Moved(string original, string binned, bool folder) => Moved.Add((original, binned, folder));
    }

    private sealed class ShellBin : IRecycleBin
    {
        public List<string> Recycled { get; } = [];

        public bool Fails { get; set; }

        public Task RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            if (Fails)
            {
                throw new IOException("the shell said no");
            }

            Recycled.AddRange(paths);
            return Task.CompletedTask;
        }
    }
}
