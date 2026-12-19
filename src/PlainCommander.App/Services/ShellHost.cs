using PlainCommander.Core.ShellHost;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PlainCommander.App.Services;

/// <summary>
/// <c>PlainCommander.exe --shell-host &lt;app process id&gt;</c>: the Windows context menu is built, shown and run in
/// this process, never in the app's, so that a shell extension that hangs or crashes takes only this one down. The app
/// talks to it through stdin and stdout (<see cref="ShellHostServer"/>).
/// </summary>
internal static class ShellHostMain
{
    public const string Switch = "--shell-host";

    /// <summary>Runs the host until the app has closed the pipe and no window of a command is left. Called before any XAML exists.</summary>
    public static unsafe int Run(int appProcessId)
    {
        PInvoke.OleInitialize(null); // the clipboard of a Copy from the menu, and the menu's drag-and-drop, need OLE
        PackagedMenu.Prewarm(); // the apps' own menu commands: read the packages while the app is still sending the first request
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), HostLines.Utf8, detectEncodingFromByteOrderMarks: false);
            using var output = new StreamWriter(Console.OpenStandardOutput(), HostLines.Utf8) { AutoFlush = true };
            return new ShellHostServer(input, output, new WindowsShellMenuRunner(appProcessId)).Run();
        }
        finally
        {
            PInvoke.OleUninitialize();
        }
    }
}

/// <summary>
/// The menu on this process's own hidden window: a "STATIC" window nobody sees, which owns the popup (it must be in
/// front for the menu to close on a click elsewhere) and gets the messages extensions draw their items with.
/// </summary>
internal sealed unsafe class WindowsShellMenuRunner(int appProcessId) : IShellMenuRunner
{
    private nint _window;

    public bool ShowMenu(HostMessage request, Action shown, Action chosen, Func<bool> cancelled)
    {
        var window = EnsureWindow();
        var owner = (nint)request.Owner;
        var hooks = new ShellMenuHooks(shown, chosen, cancelled, owner, TakeForeground: true);
        var invoked = ShellContextMenu.Show(window, request.Paths ?? [], request.X, request.Y, hooks);

        // The app may take the foreground back now; when no command opened a window it must, or the desktop would have it.
        PInvoke.AllowSetForegroundWindow((uint)appProcessId);
        if (!invoked && owner != 0)
        {
            PInvoke.SetForegroundWindow(new HWND(owner));
        }

        return invoked;
    }

    public void Cancel()
    {
        var window = Volatile.Read(ref _window);
        if (window != 0)
        {
            PInvoke.PostMessage(new HWND(window), PInvoke.WM_CANCELMODE, 0, 0); // ends the menu loop of a menu that is up
        }
    }

    public void Pump()
    {
        while (PInvoke.PeekMessage(out var message, HWND.Null, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
        {
            PInvoke.TranslateMessage(message);
            PInvoke.DispatchMessage(message);
        }
    }

    public bool HasWindows()
    {
        var found = false;
        var process = (uint)Environment.ProcessId;
        PInvoke.EnumWindows(
            (window, lParam) =>
            {
                uint owner = 0;
                _ = PInvoke.GetWindowThreadProcessId(window, &owner);
                if (owner == process && PInvoke.IsWindowVisible(window))
                {
                    found = true;
                    return false;
                }

                return true;
            },
            0);
        return found;
    }

    public void Shutdown()
    {
        PInvoke.OleFlushClipboard(); // what a Copy put on the clipboard stays there after this process is gone
        var window = Interlocked.Exchange(ref _window, 0);
        if (window != 0)
        {
            PInvoke.DestroyWindow(new HWND(window));
        }
    }

    private nint EnsureWindow()
    {
        if (_window != 0)
        {
            return _window;
        }

        fixed (char* className = "STATIC")
        fixed (char* title = "Plain Commander shell host")
        {
            var created = PInvoke.CreateWindowEx(
                WINDOW_EX_STYLE.WS_EX_TOOLWINDOW,
                className,
                title,
                WINDOW_STYLE.WS_POPUP,
                0,
                0,
                0,
                0,
                HWND.Null,
                HMENU.Null,
                HINSTANCE.Null,
                null);
            if (created == HWND.Null)
            {
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }

            Volatile.Write(ref _window, (nint)created.Value);
        }

        return _window;
    }
}

/// <summary><c>PlainCommander.exe --details-host &lt;app process id&gt;</c>: file properties are read here (see <see cref="DetailsHostServer"/>).</summary>
internal static class DetailsHostMain
{
    public const string Switch = "--details-host";

    public static int Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), HostLines.Utf8, detectEncodingFromByteOrderMarks: false);
        using var output = new StreamWriter(Console.OpenStandardOutput(), HostLines.Utf8) { AutoFlush = true };
        return new DetailsHostServer(input, output, new PlainCommander.Core.Details.WindowsFileDetails()).Run();
    }
}

/// <summary>
/// <c>PlainCommander.exe --actions-host &lt;app process id&gt;</c>: the shell opens files and recycles them here (see
/// <see cref="ActionsHostServer"/>). What it opens belongs to the user, not to this process: programs started here keep
/// running when the host ends.
/// </summary>
internal static class ActionsHostMain
{
    public const string Switch = "--actions-host";

    public static int Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), HostLines.Utf8, detectEncodingFromByteOrderMarks: false);
        using var output = new StreamWriter(Console.OpenStandardOutput(), HostLines.Utf8) { AutoFlush = true };
        return new ActionsHostServer(input, output, new ShellActions()).Run();
    }
}

/// <summary>The shell's own work: <see cref="ShellLauncher.Open"/> and the Recycle Bin of Explorer.</summary>
internal sealed class ShellActions : IShellActions
{
    public void Open(string path, string folder) => OnStaThread(() => new ShellLauncher().Open(path, folder));

    public void Recycle(IReadOnlyList<string> paths, nint owner) =>
        new RecycleBin(() => owner).RecycleAsync(paths, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The shell's COM objects expect an STA thread; the host's request threads are not.</summary>
    private static void OnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Shell open",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }
}

