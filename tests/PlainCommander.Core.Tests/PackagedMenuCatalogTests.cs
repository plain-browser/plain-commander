using AwesomeAssertions;
using PlainCommander.Core.ShellHost;
using Xunit;

namespace PlainCommander.Core.Tests;

public sealed class PackagedMenuCatalogTests
{
    private static readonly Guid Notepad = Guid.Parse("CA6CC9F1-867A-481E-951E-A28C5E4F01EA");
    private static readonly Guid Terminal = Guid.Parse("9f156763-7844-4dc4-b2b1-901f640f5155");
    private static readonly Guid Paint = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Paint2 = Guid.Parse("11111111-2222-3333-4444-666666666666");

    // The shape the real manifests have (Notepad's and Terminal's, namespaces and all).
    private const string NotepadManifest = """
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
          <Applications><Application Id="App"><Extensions>
            <desktop4:Extension Category="windows.fileExplorerContextMenus" xmlns:desktop4="http://schemas.microsoft.com/appx/manifest/desktop/windows10/4">
              <desktop4:FileExplorerContextMenus>
                <desktop4:ItemType Type="*"><desktop4:Verb Id="OpenInNotepad" Clsid="CA6CC9F1-867A-481E-951E-A28C5E4F01EA" /></desktop4:ItemType>
                <desktop5:ItemType Type="Directory" xmlns:desktop5="http://schemas.microsoft.com/appx/manifest/desktop/windows10/5"><desktop5:Verb Id="OpenInNotepad" Clsid="CA6CC9F1-867A-481E-951E-A28C5E4F01EA" /></desktop5:ItemType>
              </desktop4:FileExplorerContextMenus>
            </desktop4:Extension>
          </Extensions></Application></Applications>
        </Package>
        """;

    private const string TerminalManifest = """
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
          <Applications><Application Id="App"><Extensions>
            <desktop4:Extension Category="windows.fileExplorerContextMenus" xmlns:desktop4="http://schemas.microsoft.com/appx/manifest/desktop/windows10/4">
              <desktop4:FileExplorerContextMenus>
                <desktop5:ItemType Type="Directory" xmlns:desktop5="http://schemas.microsoft.com/appx/manifest/desktop/windows10/5"><desktop5:Verb Id="OpenTerminalHere" Clsid="9f156763-7844-4dc4-b2b1-901f640f5155" /></desktop5:ItemType>
                <desktop5:ItemType Type="Directory\Background" xmlns:desktop5="http://schemas.microsoft.com/appx/manifest/desktop/windows10/5"><desktop5:Verb Id="OpenTerminalHere" Clsid="9f156763-7844-4dc4-b2b1-901f640f5155" /></desktop5:ItemType>
              </desktop4:FileExplorerContextMenus>
            </desktop4:Extension>
          </Extensions></Application></Applications>
        </Package>
        """;

    private static PackagedMenuCatalog Catalog()
    {
        var catalog = new PackagedMenuCatalog();
        catalog.Add("Notepad_1", "Notepad", PackagedMenuCatalog.ReadManifest(NotepadManifest));
        catalog.Add("Terminal_1", "Terminal", PackagedMenuCatalog.ReadManifest(TerminalManifest));
        catalog.Add("Paint_1", "Paint", [(".png", "Edit", Paint), (".png", "Edit2", Paint2), (".jpg", "Edit", Paint)]);
        return catalog;
    }

    private static string[] Apps(IEnumerable<IGrouping<string, PackagedMenuCommand>> groups) => groups.Select(g => g.First().AppName).ToArray();

    [Fact]
    public void Reads_the_item_types_and_verbs_of_a_real_manifest()
    {
        PackagedMenuCatalog.ReadManifest(NotepadManifest).Should().BeEquivalentTo(
            [("*", "OpenInNotepad", Notepad), ("Directory", "OpenInNotepad", Notepad)]);
    }

    [Fact]
    public void A_manifest_without_the_extension_is_skipped_before_it_is_parsed()
    {
        PackagedMenuCatalog.MayHaveCommands("<Package/>").Should().BeFalse();
        PackagedMenuCatalog.MayHaveCommands(NotepadManifest).Should().BeTrue();
    }

    [Theory]
    [InlineData("not xml at all <<<")]
    [InlineData("")]
    [InlineData("<Package><Extension Category=\"windows.fileExplorerContextMenus\"><ItemType Type=\"*\"><Verb Id=\"x\" Clsid=\"nope\"/></ItemType></Extension></Package>")]
    [InlineData("<Package><Extension Category=\"windows.fileExplorerContextMenus\"><ItemType><Verb Id=\"x\" Clsid=\"CA6CC9F1-867A-481E-951E-A28C5E4F01EA\"/></ItemType></Extension></Package>")]
    public void Broken_manifests_give_nothing_and_do_not_throw(string manifest)
    {
        PackagedMenuCatalog.ReadManifest(manifest).Should().BeEmpty();
    }

    [Fact]
    public void A_text_file_gets_the_commands_registered_for_every_file()
    {
        Apps(Catalog().Match([".txt"])).Should().Equal("Notepad");
    }

    [Fact]
    public void A_folder_gets_notepad_and_terminal_in_the_order_of_their_names()
    {
        Apps(Catalog().Match(["Directory"])).Should().Equal("Notepad", "Terminal");
    }

    [Fact]
    public void An_image_gets_paint_with_both_of_its_commands_and_notepad()
    {
        var groups = Catalog().Match([".png"]);
        Apps(groups).Should().Equal("Notepad", "Paint");
        groups.Single(g => g.First().AppName == "Paint").Select(c => c.Verb).Should().BeEquivalentTo("Edit", "Edit2");
    }

    [Fact]
    public void Only_commands_registered_for_every_selected_kind_apply()
    {
        // a png and a jpg: only Paint's "Edit" is on both, and Notepad (every file) too
        var groups = Catalog().Match([".png", ".jpg"]);
        Apps(groups).Should().Equal("Notepad", "Paint");
        groups.Single(g => g.First().AppName == "Paint").Select(c => c.Verb).Should().Equal("Edit");

        // a file and a folder: Notepad is registered for both, Terminal only for folders
        Apps(Catalog().Match([".txt", "Directory"])).Should().Equal("Notepad");
    }

    [Fact]
    public void The_extension_is_matched_without_regard_to_case()
    {
        Apps(Catalog().Match([".PNG"])).Should().Contain("Paint");
    }

    [Fact]
    public void A_file_without_an_extension_gets_only_the_commands_for_every_file()
    {
        Apps(Catalog().Match([""])).Should().Equal("Notepad");
    }

    [Fact]
    public void Nothing_selected_gives_nothing()
    {
        Catalog().Match([]).Should().BeEmpty();
    }

    [Fact]
    public void The_background_of_a_folder_is_its_own_type()
    {
        Apps(Catalog().Match([@"Directory\Background"])).Should().Equal("Terminal");
    }

    [Theory]
    [InlineData(@"C:\work\a.txt", false, ".txt")]
    [InlineData(@"C:\work\Makefile", false, "")]
    [InlineData(@"C:\work\dir", true, "Directory")]
    [InlineData(@"C:\", true, "Drive")]
    [InlineData(@"D:\x\", true, "Directory")]
    public void An_item_type_is_its_extension_or_directory_or_drive(string path, bool isFolder, string expected)
    {
        // Path.GetPathRoot is the host's idea of a root: on Linux "C:\" is just a name, so only check what holds there
        if (!OperatingSystem.IsWindows() && expected is "Drive" or "Directory" && path.Contains('\\'))
        {
            return;
        }

        PackagedMenuCatalog.ItemType(path, isFolder).Should().Be(expected);
    }
}
