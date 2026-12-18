using PlainCommander.Core.ShellHost;
using PlainCommander.Presentation;

namespace PlainCommander.App.Services;

/// <summary>
/// Enter on a file: the shell opens it in the actions host, so that a file type handler or a scanner that hangs or
/// crashes cannot take the app down. Called off the UI thread (see <c>PanelViewModel.OpenAsync</c>), so it waits for
/// the host. F4 and the command line stay in the app: they start the user's own program, not a handler.
/// </summary>
internal sealed class HostLauncher(ILauncher inner, ShellActionsClient client) : ILauncher
{
    public void Open(string path, string workingDirectory) => client.OpenAsync(path, workingDirectory).GetAwaiter().GetResult();

    public void Edit(string editor, string path, string workingDirectory) => inner.Edit(editor, path, workingDirectory);

    public void RunCommand(string command, string workingDirectory) => inner.RunCommand(command, workingDirectory);
}
