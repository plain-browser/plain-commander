using System.IO.Compression;
using AwesomeAssertions;
using PlainCommander.Core.Crypto;
using PlainCommander.Core.Operations;
using Xunit;

namespace PlainCommander.Core.Tests.Operations;

/// <summary>Windows rules for data from elsewhere: the internet mark, hidden streams, checksum files naming other computers.</summary>
public sealed class UntrustedNamesTests : IDisposable
{
    private const string Mark = ":Zone.Identifier";
    private static readonly DateTime T0 = new(2024, 5, 6, 7, 8, 10, DateTimeKind.Utc);
    private readonly Sandbox _s = new();

    public void Dispose() => _s.Dispose();

    private string Zip(params string[] names)
    {
        var path = _s.P("dl.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in names)
        {
            var entry = zip.CreateEntry(name);
            entry.LastWriteTime = new DateTimeOffset(T0);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("content of " + name);
        }

        return path;
    }

    private static void SetZone(string file, int zone) =>
        File.WriteAllText(file + Mark, $"[ZoneTransfer]\r\nZoneId={zone}\r\nHostUrl=https://example.com/?token=secret\r\n");

    private static void OnlyWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "NTFS streams and UNC paths are Windows features");

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public async Task Extracted_files_get_the_zone_of_the_archive(int? zone, bool marked)
    {
        OnlyWindows();
        var zip = Zip("setup.exe", "sub/b.txt");
        if (zone is { } z)
        {
            SetZone(zip, z);
        }

        await Run.Async(new ArchiveExtractOperation([zip], new TransferTarget(_s.Dir("out"), null), ownFolders: false), token: TestContext.Current.CancellationToken);
        var temp = ArchiveExtractOperation.ExtractToTemp(Path.Combine(zip, "setup.exe"));
        try
        {
            foreach (var file in new[] { _s.P("out", "setup.exe"), _s.P("out", "sub", "b.txt"), temp })
            {
                File.Exists(file + Mark).Should().Be(marked);
                if (marked)
                {
                    File.ReadAllText(file + Mark).Should().Be($"[ZoneTransfer]\r\nZoneId={zone}\r\n", "the address is not passed on");
                }
            }

            File.ReadAllText(_s.P("out", "setup.exe")).Should().Be("content of setup.exe");
            File.GetLastWriteTimeUtc(_s.P("out", "setup.exe")).Should().Be(File.GetLastWriteTimeUtc(_s.P("out", "sub", "b.txt")));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(temp)!, recursive: true);
        }
    }

    [Fact]
    public async Task A_changed_archive_keeps_its_mark()
    {
        OnlyWindows();
        var zip = Zip("a.txt", "b.txt");
        SetZone(zip, 3);

        var result = await Run.Async(new ArchiveUpdateOperation(zip, ArchiveEdit.Remove(["b.txt"])), token: TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(OperationOutcome.Completed);
        File.Exists(zip + Mark).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decrypted_files_get_the_zone_of_the_pce_file(bool folder)
    {
        OnlyWindows();
        var token = TestContext.Current.CancellationToken;
        var source = folder ? _s.P("data") : _s.File("data.txt", "secret", T0);
        if (folder)
        {
            _s.File("data/x/y.txt", "secret", T0);
        }

        await Run.Async(new EncryptOperation([source], ".pce", "pw", options: PceOptions.Fast), token: token);
        var pce = Directory.GetFiles(_s.Root, "*.pce").Should().ContainSingle().Subject;
        SetZone(pce, 3);
        var target = _s.P("plain");

        PceFile.Decrypt(pce, "pw", target, null, token);

        var file = folder ? Path.Combine(target, "x", "y.txt") : target;
        File.ReadAllText(file).Should().Be("secret");
        File.Exists(file + Mark).Should().BeTrue();
        File.GetLastWriteTimeUtc(file).Should().Be(T0);
    }

    [Fact]
    public async Task A_colon_in_an_entry_name_makes_a_visible_file_not_a_stream()
    {
        OnlyWindows();
        var zip = Zip("doc.txt", "doc.txt:hidden", "10:30.log");

        var result = await Run.Async(new ArchiveExtractOperation([zip], new TransferTarget(_s.Dir("out"), null), ownFolders: false), token: TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(OperationOutcome.Completed);
        Directory.GetFiles(_s.P("out")).Select(Path.GetFileName).Should().BeEquivalentTo(["doc.txt", "doc.txt_hidden", "10_30.log"]);
        NativeFile.NamedStreams(_s.P("out", "doc.txt")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(@"C:\data", @"\\server\share\x")]
    [InlineData(@"C:\data", "//server/share/x")]
    [InlineData(@"C:\data", @"\\?\UNC\server\share\x")]
    [InlineData(@"C:\data", @"\\?\unc\server\share\x")]
    [InlineData(@"C:\data", @"\??\UNC\server\share\x")]
    [InlineData(@"C:\data", @"\\.\pipe\x")]
    [InlineData(@"C:\data", "NUL")]
    [InlineData(@"\\nas\files\a", @"\\other\files\x")]
    [InlineData(@"\\nas\files\a", @"\\nas\else\x")]
    public void A_checksum_line_never_leads_to_another_computer_or_a_device(string folder, string name)
    {
        OnlyWindows();
        ChecksumVerifyOperation.Locate(folder, name).Should().BeNull();
    }

    [Theory]
    [InlineData(@"C:\data", "sub/a.txt", @"C:\data\sub\a.txt")]
    [InlineData(@"C:\data", @"..\a.txt", @"C:\a.txt")]
    [InlineData(@"C:\data", @"D:\a.txt", @"D:\a.txt")]
    [InlineData(@"\\nas\files\a", "b.txt", @"\\nas\files\a\b.txt")]
    [InlineData(@"\\?\C:\data.", "b.txt", @"\\?\C:\data.\b.txt")]
    [InlineData(@"\\?\UNC\nas\files\a.", "b.txt", @"\\?\UNC\nas\files\a.\b.txt")]
    public void Checksum_lines_for_local_files_and_the_same_share_still_work(string folder, string name, string expected)
    {
        OnlyWindows();
        ChecksumVerifyOperation.Locate(folder, name).Should().Be(expected);
    }

    [Fact]
    public async Task A_refused_checksum_line_is_reported_and_the_rest_is_checked()
    {
        OnlyWindows();
        _s.File("a.txt", "abc");
        var sums = _s.File("s.sha256", new string('0', 64) + " *\\\\localhost\\c$\\x\n" + "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad *a.txt\n");
        var prompts = new ScriptedPrompts(errors: [ErrorChoice.Skip]);
        var verify = new ChecksumVerifyOperation(sums);

        await Run.Async(verify, prompts, token: TestContext.Current.CancellationToken);

        prompts.Errors.Should().ContainSingle().Which.Should().BeOfType<OutsideFolderException>();
        verify.Report.Matched.Should().Equal("a.txt");
        verify.Report.Missing.Should().BeEmpty();
    }
}
