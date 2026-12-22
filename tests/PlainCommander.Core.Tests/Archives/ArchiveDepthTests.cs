using System.IO.Compression;
using AwesomeAssertions;
using PlainCommander.Core.Archives;
using PlainCommander.Core.Tests.Operations;
using Xunit;

namespace PlainCommander.Core.Tests.Archives;

/// <summary>A small zip with thousands of nested folders overflowed the stack, which ends the process.</summary>
public sealed class ArchiveDepthTests : IDisposable
{
    private readonly Sandbox _s = new();

    public void Dispose() => _s.Dispose();

    private string Zip(int folders)
    {
        var file = _s.P($"deep{folders}.zip");
        using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(string.Concat(Enumerable.Repeat("a/", folders)) + "x.txt").Open());
        writer.Write("deep");
        return file;
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(8000)]
    [InlineData(32000)]
    public void Too_deep_is_an_error_of_the_archive(int folders) =>
        FluentActions.Invoking(() => ArchiveCatalog.Open(Zip(folders))).Should().Throw<NotAnArchiveException>();

    [Fact]
    public void Deep_but_allowed_lists_every_folder()
    {
        var catalog = ArchiveCatalog.Open(Zip(ArchiveCatalog.MaxDepth - 1));

        catalog.Count.Should().Be(ArchiveCatalog.MaxDepth);
        catalog.List("a/a").Single().Name.Should().Be("a");
        catalog.FilesUnder(string.Empty).Single().Size.Should().Be(4);
    }
}
