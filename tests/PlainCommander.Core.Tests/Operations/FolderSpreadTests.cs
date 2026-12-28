using AwesomeAssertions;
using PlainCommander.Core.Operations;
using Xunit;

namespace PlainCommander.Core.Tests.Operations;

public sealed class FolderSpreadTests : IDisposable
{
    private readonly Sandbox _s = new();

    public void Dispose() => _s.Dispose();

    private static string[] Order(int workers, params string[] files) => FolderSpread.Order(files, static f => f[..1], workers).ToArray();

    [Fact]
    public void Files_come_alternately_from_as_many_folders_as_there_are_workers()
    {
        Order(2, "a1", "a2", "a3", "b1", "c1", "c2").Should().Equal("a1", "b1", "a2", "c1", "a3", "c2");
        Order(8, "a1", "a2", "b1").Should().Equal("a1", "b1", "a2");
        Order(8).Should().BeEmpty();
    }

    [Fact]
    public void One_worker_keeps_the_order() => Order(1, "a1", "a2", "b1", "b2").Should().Equal("a1", "a2", "b1", "b2");

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task A_tree_is_copied_moved_and_deleted_whole(int parallelism)
    {
        for (var i = 0; i < 60; i++)
        {
            _s.File($"src/d{i % 7}/sub{i % 3}/f{i}.txt", $"content {i}");
        }

        File.WriteAllBytes(_s.P("src", "d0", "big.bin"), new byte[5 << 20]);
        _s.Dir("src", "empty", "deeper");
        _s.Dir("out");
        _s.Dir("moved");

        var copy = await Run.Async(new TransferOperation(TransferKind.Copy, [_s.P("src")], new TransferTarget(_s.P("out"), null), parallelism));
        copy.Outcome.Should().Be(OperationOutcome.Completed);
        Tree("out/src").Should().BeEquivalentTo(Tree("src")).And.HaveCount(61);
        Directory.Exists(_s.P("out", "src", "empty", "deeper")).Should().BeTrue();

        // into an existing folder: item by item, not one rename
        _s.File("moved/src/there.txt");
        var move = await Run.Async(new TransferOperation(TransferKind.Move, [_s.P("out", "src")], new TransferTarget(_s.P("moved"), null), parallelism));
        move.Outcome.Should().Be(OperationOutcome.Completed);
        Directory.Exists(_s.P("out", "src")).Should().BeFalse();
        Tree("moved/src").Should().HaveCount(62);

        var delete = await Run.Async(new DeleteOperation([_s.P("moved")], parallelism));
        delete.Outcome.Should().Be(OperationOutcome.Completed);
        Directory.Exists(_s.P("moved")).Should().BeFalse();
    }

    private Dictionary<string, long> Tree(string folder)
    {
        var root = _s.P(folder.Split('/'));
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f), f => new FileInfo(f).Length);
    }
}
