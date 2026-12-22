using AwesomeAssertions;
using PlainCommander.Core.Operations;
using Xunit;

namespace PlainCommander.Core.Tests.Operations;

/// <summary>A program named in the settings must never come from the folder the panel shows.</summary>
public sealed class ProgramPathTests
{
    private static readonly string Base = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pc-programs"));
    private static readonly string System32 = Path.Combine(Base, "system");
    private static readonly string Tools = Path.Combine(Base, "tools");
    private static readonly string Panel = Path.Combine(Base, "downloads");

    private static (string Program, string WorkingDirectory) Resolve(string program, string[] path, params string[] files) =>
        ProgramPath.Resolve(program, Panel, System32, [System32, .. path], [".EXE", ".CMD"], files.Contains);

    [Fact]
    public void A_name_comes_from_the_system_folder_not_from_the_panel()
    {
        var real = Path.Combine(System32, "notepad.exe");

        Resolve("notepad.exe", [Tools], Path.Combine(Panel, "notepad.exe"), Path.Combine(Tools, "notepad.exe"), real).Should().Be((real, Panel));
    }

    [Fact]
    public void A_name_without_extension_is_found_in_path()
    {
        var code = Path.Combine(Tools, "code.CMD");

        Resolve("code", [Tools], code).Should().Be((code, Panel));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("tools")]
    public void A_relative_folder_in_path_is_not_searched(string relative) =>
        Resolve("ed.exe", [relative], Path.Combine(relative, "ed.exe"), Path.Combine(Panel, "ed.exe")).Should().Be(("ed.exe", System32));

    [Theory]
    [InlineData("notepad++.exe")]
    [InlineData("bin/ed.exe")]
    public void What_is_not_found_starts_in_the_system_folder(string program) =>
        Resolve(program, [Tools], Path.Combine(Panel, program)).Should().Be((program, System32));

    [Fact]
    public void A_full_path_stays()
    {
        var full = Path.Combine(Tools, "my editor.exe");

        Resolve(full, []).Should().Be((full, Panel));
        Resolve($"\"{full}\"", []).Should().Be((full, Panel));
    }
}
