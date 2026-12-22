using System.Diagnostics;
using PlainCommander.Core.Operations;
using PlainCommander.Presentation;

namespace PlainCommander.App.Services;

internal sealed class ShellLauncher : ILauncher
{
    public void Open(string path, string workingDirectory)
    {
        using var _ = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            WorkingDirectory = workingDirectory,
        });
    }

    public void Edit(string editor, string path, string workingDirectory)
    {
        var (program, folder) = ProgramPath.Resolve(editor, workingDirectory);
        using var _ = Process.Start(new ProcessStartInfo(program)
        {
            Arguments = $"\"{path}\"",
            UseShellExecute = true,
            WorkingDirectory = folder,
        });
    }

    /// <summary>
    /// cmd /c in its own console window: console programs show their output
    /// there, GUI programs start and the window goes away. Nothing is captured, so nothing can hang the UI.
    /// The full path matters: for a bare name the shell looks in the working folder first, so a "cmd.exe" lying in the
    /// panel's folder would run instead of Windows' own.
    /// </summary>
    public void RunCommand(string command, string workingDirectory)
    {
        using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/c " + command,
            UseShellExecute = true,
            WorkingDirectory = workingDirectory,
        });
    }
}
