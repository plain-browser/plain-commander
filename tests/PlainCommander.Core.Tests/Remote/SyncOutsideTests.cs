using AwesomeAssertions;
using PlainCommander.Core.Compare;
using PlainCommander.Core.Operations;
using PlainCommander.Core.Remote;
using PlainCommander.Core.Tests.Operations;
using Xunit;

namespace PlainCommander.Core.Tests.Remote;

/// <summary>A server chooses the names it lists; synchronizing never follows one out of the local folder.</summary>
public sealed class SyncOutsideTests : IDisposable
{
    private readonly Sandbox _local = new();
    private readonly Sandbox _server = new();

    public void Dispose()
    {
        _local.Dispose();
        _server.Dispose();
    }

    [Theory]
    [InlineData(@"..\..\victim.txt")]
    [InlineData(@"sub\..\..\..\victim.txt")]
    [InlineData(@"..")]
    [InlineData(@"..\..")]
    [InlineData("../../victim.txt")]
    [InlineData(@"C:\victim.txt")]
    public async Task A_name_leading_out_is_an_error_in_both_directions_and_the_rest_is_copied(string hostile)
    {
        Assert.SkipWhen(hostile.StartsWith("C:", StringComparison.Ordinal) && !OperatingSystem.IsWindows(), "drives exist on Windows only");
        var token = TestContext.Current.CancellationToken;
        var folder = _local.Dir("a", "sync");
        _local.File("victim.txt", "mine");
        _server.File(Path.Combine("R", "good.txt"), "good");
        _server.File("victim.txt", "from server");
        await using var server = new FolderServer(_server.Root);

        foreach (var action in new[] { SyncAction.CopyToLeft, SyncAction.CopyToRight })
        {
            var prompts = new ScriptedPrompts(errors: [ErrorChoice.Skip]);
            SyncItem[] items = [new(hostile, Difference.OnlyRight, action), new("good.txt", Difference.OnlyRight, SyncAction.CopyToLeft)];

            var result = await Run.Async(new SyncOperation(folder, FolderServer.At("/R"), items, remote: server.Connections), prompts, token: token);

            result.Outcome.Should().Be(OperationOutcome.CompletedWithSkips);
            prompts.Errors.Should().ContainSingle().Which.Should().BeOfType<OutsideFolderException>();
            File.ReadAllText(_local.P("victim.txt")).Should().Be("mine");
            File.ReadAllText(_server.P("victim.txt")).Should().Be("from server");
            Directory.GetFileSystemEntries(folder).Should().Equal(Path.Combine(folder, "good.txt"));
        }
    }

    [Fact]
    public async Task A_listed_name_is_caught_from_the_comparison_on()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the folder behind the test server cannot hold such a name on Windows");
        var token = TestContext.Current.CancellationToken;
        var folder = _local.Dir("a", "sync");
        _local.File("victim.txt", "mine");
        _server.Dir("R");
        File.WriteAllText(_server.P("R", @"..\..\victim.txt"), "x");
        _server.File("victim.txt", "from server");
        await using var server = new FolderServer(_server.Root);
        await using var right = new RemoteCompareSide(server.Connections, FolderServer.At("/R"));
        var plan = SyncPlan.From(await DirectoryCompare.RunAsync(new DiskCompareSide(folder), right, new CompareOptions(Subfolders: true), token: token));
        var prompts = new ScriptedPrompts(errors: [ErrorChoice.Skip]);

        await Run.Async(new SyncOperation(folder, FolderServer.At("/R"), plan, remote: server.Connections), prompts, token: token);

        plan.Should().ContainSingle();
        prompts.Errors.Should().ContainSingle();
        File.ReadAllText(_local.P("victim.txt")).Should().Be("mine");
    }
}
