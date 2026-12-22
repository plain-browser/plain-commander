namespace PlainCommander.Core.Operations;

/// <summary>
/// Finds a program given by name alone ("notepad.exe") without looking in the working folder. The shell looks there
/// first, and the working folder is whatever the panel shows: a program of that name in a downloaded or unpacked
/// folder would run instead of the user's.
/// </summary>
public static class ProgramPath
{
    /// <summary>
    /// The program to start and the folder to start it in. A path stays as it is. A name is looked up in the system
    /// folders, then in PATH; one found nowhere is left to the shell (App Paths knows programs that are not in PATH), but
    /// started in the system folder, where nothing can be planted.
    /// </summary>
    public static (string Program, string WorkingDirectory) Resolve(string program, string workingDirectory) =>
        Resolve(
            program,
            workingDirectory,
            Environment.SystemDirectory,
            [Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows), .. Split(Environment.GetEnvironmentVariable("PATH"))],
            Split(Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD"),
            File.Exists);

    internal static (string Program, string WorkingDirectory) Resolve(
        string program, string workingDirectory, string systemDirectory, IEnumerable<string> folders, IReadOnlyList<string> extensions, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        var name = program.Trim().Trim('"');
        if (Path.IsPathFullyQualified(name))
        {
            return (name, workingDirectory);
        }

        if (name.Length > 0 && name.IndexOfAny(['/', '\\', ':']) < 0)
        {
            string[] names = Path.HasExtension(name) ? [name] : [.. extensions.Select(e => name + e)];
            foreach (var folder in folders.Select(static f => f.Trim('"')).Where(Path.IsPathFullyQualified)) // "." in PATH is the working folder again
            {
                foreach (var candidate in names)
                {
                    var full = Path.Combine(folder, candidate);
                    if (exists(full))
                    {
                        return (full, workingDirectory);
                    }
                }
            }
        }

        return (program, systemDirectory);
    }

    private static string[] Split(string? list) =>
        (list ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
