using System.Diagnostics;
using System.Runtime.InteropServices;
using PlainCommander.Core.ShellHost;
using Serilog;
using Windows.Management.Deployment;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PlainCommander.App.Services;

/// <summary>
/// The commands of packaged apps in a shell menu: "Edit in Notepad", "Open in Terminal", "Edit with Paint". Explorer's
/// classic IContextMenu does not list them: the apps declare them in their manifests (IExplorerCommand), and
/// Explorer adds them to its own menu. This asks the installed packages, creates the commands of the ones that apply
/// to the selection and adds them to the popup menu under ids of their own, above the classic range.
/// Like the classic handlers they run in whatever process builds the menu: the shell host, or the app when the host
/// is switched off.
/// </summary>
internal sealed unsafe class PackagedMenu : IDisposable
{
    /// <summary>The first command id: above the classic handlers' (1–0x7FFF).</summary>
    internal const uint FirstId = 0x8000;

    private const int MaxCommands = 256;
    private const int MaxDepth = 3;

    // IExplorerCommand state and flags (EXPCMDSTATE, EXPCMDFLAGS)
    private const uint StateDisabled = 0x1;
    private const uint StateHidden = 0x2;
    private const uint StateChecked = 0x4;
    private const uint FlagHasSubCommands = 0x1;
    private const uint FlagIsSeparator = 0x8;
    private const uint FlagSeparatorBefore = 0x20;
    private const uint FlagSeparatorAfter = 0x40;

    /// <summary>How long the apps get, all together: one that is slower is left out and not asked again until it answers.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    private static readonly Lazy<Task<PackagedMenuCatalog>> CatalogTask = new(() => Task.Run(LoadCatalog));
    private static readonly HashSet<string> Stalled = [];

    private readonly List<(IExplorerCommand Command, IShellItemArray Items)> _commands = [];
    private readonly List<HMENU> _submenus = [];

    /// <summary>Starts reading the installed packages now, so the first menu does not wait for it.</summary>
    public static void Prewarm() => _ = CatalogTask.Value;

    /// <summary>True when <paramref name="id"/> is one of this menu's commands.</summary>
    public bool Owns(uint id) => id >= FirstId && id - FirstId < _commands.Count;

    /// <summary>Adds the commands that apply to <paramref name="paths"/> to <paramref name="popup"/>. Null when there are none.</summary>
    public static PackagedMenu? AddTo(HMENU popup, IShellItemArray items, IReadOnlyList<string> paths)
    {
        PackagedMenu? menu = null;
        try
        {
            var clock = Stopwatch.StartNew();
            var task = CatalogTask.Value;
            if (!task.Wait(Budget))
            {
                return null;
            }

            var types = paths.Select(p => PackagedMenuCatalog.ItemType(p, Directory.Exists(p))).ToList();
            var groups = task.Result.Match(types);
            if (groups.Count == 0)
            {
                return null;
            }

            menu = new PackagedMenu();
            var entries = new List<(string Title, uint Id, HMENU Submenu, uint State, bool Before, bool After)>();
            foreach (var group in groups)
            {
                if (clock.Elapsed > Budget)
                {
                    break;
                }

                lock (Stalled)
                {
                    if (Stalled.Contains(group.Key))
                    {
                        continue; // still stuck from an earlier menu
                    }
                }

                var built = menu.BuildApp(group, items, clock);
                if (built.Count > 0)
                {
                    entries.AddRange(built);
                }
            }

            if (entries.Count == 0)
            {
                menu.Dispose();
                return null;
            }

            Insert(popup, entries);
            return menu;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Packaged menu commands left out");
            menu?.Dispose();
            return null;
        }
    }

    /// <summary>Runs the chosen command on the selection it was built for.</summary>
    public void Invoke(uint id)
    {
        var (command, items) = _commands[(int)(id - FirstId)];
        try
        {
            // The user has just clicked here, so this process may hand the foreground on: the app that opens a window
            // for the command (Notepad, Terminal) is not ours, and without this it only flashes in the taskbar.
            PInvoke.AllowSetForegroundWindow(uint.MaxValue); // ASFW_ANY
            _ = PInvoke.CoAllowSetForegroundWindow(command, null); // and the COM server of the command, as Explorer does
            command.Invoke(items, null!);
        }
        catch (COMException ex)
        {
            Log.Debug(ex, "A packaged menu command failed");
        }
    }

    public void Dispose()
    {
        foreach (var (command, items) in _commands)
        {
            ReleaseQuietly(command);
            ReleaseQuietly(items);
        }

        _commands.Clear();
        _submenus.Clear(); // destroyed with the popup that holds them
    }

    private static void ReleaseQuietly(object value)
    {
        try
        {
            Marshal.ReleaseComObject(value);
        }
        catch (ArgumentException)
        {
            // not a COM object any more
        }
    }

    private static PackagedMenuCatalog LoadCatalog()
    {
        var catalog = new PackagedMenuCatalog();
        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage || package.Status.Disabled || package.Status.NeedsRemediation)
                    {
                        continue;
                    }

                    var manifestPath = Path.Combine(package.InstalledPath, "AppxManifest.xml");
                    if (!File.Exists(manifestPath))
                    {
                        continue;
                    }

                    var manifest = File.ReadAllText(manifestPath);
                    if (!PackagedMenuCatalog.MayHaveCommands(manifest))
                    {
                        continue;
                    }

                    var name = string.IsNullOrWhiteSpace(package.DisplayName) ? package.Id.Name : package.DisplayName;
                    catalog.Add(package.Id.FullName, name, PackagedMenuCatalog.ReadManifest(manifest));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
                {
                    // one package we cannot read must not hide the others
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not list the packaged menu commands");
        }

        Log.Debug("Packaged menu commands read in {Ms} ms", clock.ElapsedMilliseconds);
        return catalog;
    }

    /// <summary>The menu entries of one app: its command itself when it has one, a submenu named after the app when it has several.</summary>
    private List<(string Title, uint Id, HMENU Submenu, uint State, bool Before, bool After)> BuildApp(
        IGrouping<string, PackagedMenuCommand> group, IShellItemArray items, Stopwatch clock)
    {
        var entries = new List<(string, uint, HMENU, uint, bool, bool)>();
        using var cancellation = new CallCancellation(Budget - clock.Elapsed);
        try
        {
            foreach (var registration in group.OrderBy(c => c.Verb, StringComparer.Ordinal))
            {
                if (Create(registration) is { } command)
                {
                    AddCommand(command, items, entries, 0);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Packaged menu commands of {App} left out", group.First().AppName);
        }

        if (cancellation.Fired || clock.Elapsed > Budget)
        {
            lock (Stalled)
            {
                Stalled.Add(group.Key);
            }

            _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ =>
            {
                lock (Stalled)
                {
                    Stalled.Remove(group.Key);
                }
            });
            Log.Debug("{App} was too slow with its menu commands", group.First().AppName);
            return [];
        }

        if (entries.Count(e => e.Item2 != 0 || e.Item3 != HMENU.Null) > 1)
        {
            var submenu = PInvoke.CreatePopupMenu();
            _submenus.Add(submenu);
            foreach (var (title, id, sub, state, _, _) in entries)
            {
                InsertItem(submenu, uint.MaxValue, title, id, sub, state);
            }

            return [(group.First().AppName, 0, submenu, 0, false, false)];
        }

        return entries;
    }

    private static IExplorerCommand? Create(PackagedMenuCommand registration)
    {
        var type = Type.GetTypeFromCLSID(registration.ClassId);
        if (type is null)
        {
            return null;
        }

        object? instance;
        try
        {
            instance = Activator.CreateInstance(type);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TypeLoadException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Could not create the packaged command {Id}", registration.ClassId);
            return null;
        }

        if (instance is IInitializeCommand init && registration.Verb.Length > 0)
        {
            try
            {
                init.Initialize(registration.Verb, null!);
            }
            catch (COMException)
            {
                ReleaseQuietly(instance);
                return null;
            }
        }

        if (instance is IExplorerCommand command)
        {
            return command;
        }

        ReleaseQuietly(instance!);
        return null;
    }

    private void AddCommand(IExplorerCommand command, IShellItemArray items, List<(string, uint, HMENU, uint, bool, bool)> target, int depth)
    {
        if (_commands.Count >= MaxCommands || depth > MaxDepth)
        {
            return;
        }

        uint state;
        try
        {
            command.GetState(items, true, out var s);
            state = (uint)s;
        }
        catch (COMException)
        {
            return;
        }

        if ((state & StateHidden) != 0)
        {
            return;
        }

        uint flags;
        try
        {
            command.GetFlags(out var f);
            flags = (uint)f;
        }
        catch (COMException)
        {
            flags = 0;
        }

        if ((flags & FlagIsSeparator) != 0)
        {
            return; // separators are made from the Before/After flags
        }

        string title;
        try
        {
            command.GetTitle(items, out var titleText);
            if (titleText.Value is null)
            {
                return;
            }

            title = titleText.ToString();
            PInvoke.CoTaskMemFree(titleText.Value);
        }
        catch (COMException)
        {
            return;
        }

        if (string.IsNullOrEmpty(title))
        {
            return;
        }

        var menuState = (state & StateDisabled) != 0 ? 1u : 0u;
        if ((state & StateChecked) != 0)
        {
            menuState |= 2u;
        }

        var before = (flags & FlagSeparatorBefore) != 0;
        var after = (flags & FlagSeparatorAfter) != 0;
        if ((flags & FlagHasSubCommands) != 0)
        {
            var submenu = PInvoke.CreatePopupMenu();
            _submenus.Add(submenu);
            var subEntries = new List<(string, uint, HMENU, uint, bool, bool)>();
            IEnumExplorerCommand? enumerator = null;
            try
            {
                command.EnumSubCommands(out enumerator);
            }
            catch (COMException)
            {
                // no subcommands after all
            }

            if (enumerator is not null)
            {
                for (var i = 0; i < MaxCommands && _commands.Count < MaxCommands; i++)
                {
                    var buffer = new IExplorerCommand[1];
                    uint fetched = 0;
                    try
                    {
                        enumerator.Next(1, buffer, &fetched);
                    }
                    catch (COMException)
                    {
                        break;
                    }

                    var sub = buffer[0];
                    if (fetched != 1 || sub is null)
                    {
                        break;
                    }

                    AddCommand(sub, items, subEntries, depth + 1);
                }

                ReleaseQuietly(enumerator);
            }

            foreach (var (subTitle, subId, subMenu, subState, subBefore, subAfter) in subEntries)
            {
                if (subBefore)
                {
                    InsertSeparator(submenu);
                }

                InsertItem(submenu, uint.MaxValue, subTitle, subId, subMenu, subState);
                if (subAfter)
                {
                    InsertSeparator(submenu);
                }
            }

            if (subEntries.Count > 0)
            {
                target.Add((title, 0, submenu, menuState, before, after));
                _commands.Add((command, items)); // keeps the parent alive with the others
                return;
            }
        }

        var id = FirstId + (uint)_commands.Count;
        _commands.Add((command, items));
        target.Add((title, id, HMENU.Null, menuState, before, after));
    }

    /// <summary>Puts the entries in the popup, after the classic menu's opening group (the verbs that open the file).</summary>
    private static void Insert(HMENU popup, List<(string Title, uint Id, HMENU Submenu, uint State, bool Before, bool After)> entries)
    {
        var count = PInvoke.GetMenuItemCount(popup);
        var position = 0;
        for (; position < count; position++)
        {
            if ((PInvoke.GetMenuState(popup, (uint)position, MENU_ITEM_FLAGS.MF_BYPOSITION) & (uint)MENU_ITEM_FLAGS.MF_SEPARATOR) != 0)
            {
                break;
            }
        }

        foreach (var (title, id, submenu, state, before, after) in entries)
        {
            if (before)
            {
                InsertSeparator(popup, (uint)position++);
            }

            InsertItem(popup, (uint)position++, title, id, submenu, state);
            if (after)
            {
                InsertSeparator(popup, (uint)position++);
            }
        }
    }

    private static void InsertSeparator(HMENU menu, uint position = uint.MaxValue)
        => PInvoke.InsertMenu(menu, position, MENU_ITEM_FLAGS.MF_BYPOSITION | MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default(PCWSTR));

    private static void InsertItem(HMENU menu, uint position, string title, uint id, HMENU submenu, uint state)
    {
        var flags = MENU_ITEM_FLAGS.MF_BYPOSITION | MENU_ITEM_FLAGS.MF_STRING;
        if ((state & 1) != 0)
        {
            flags |= MENU_ITEM_FLAGS.MF_GRAYED;
        }

        if ((state & 2) != 0)
        {
            flags |= MENU_ITEM_FLAGS.MF_CHECKED;
        }

        nuint target = id;
        if (submenu != HMENU.Null)
        {
            flags |= MENU_ITEM_FLAGS.MF_POPUP;
            target = (nuint)(nint)submenu.Value;
        }

        fixed (char* text = title)
        {
            PInvoke.InsertMenu(menu, position, flags, target, new PCWSTR(text));
        }
    }

    /// <summary>
    /// Cancels the COM calls this thread is waiting on when the time is up: an app that does not answer must not hold
    /// the menu. Only calls to other processes can be cancelled; a handler that loops in our own process is the shell
    /// host's problem, and the host is killed for it.
    /// </summary>
    private sealed class CallCancellation : IDisposable
    {
        private readonly uint _thread = PInvoke.GetCurrentThreadId();
        private readonly Timer _timer;
        private readonly object _lock = new();
        private bool _done;

        public CallCancellation(TimeSpan limit)
        {
            _ = PInvoke.CoEnableCallCancellation(null);
            _timer = new Timer(_ => Cancel(), null, limit < TimeSpan.Zero ? TimeSpan.Zero : limit, TimeSpan.FromMilliseconds(100));
        }

        public bool Fired { get; private set; }

        private void Cancel()
        {
            lock (_lock)
            {
                if (!_done)
                {
                    Fired = true;
                    _ = PInvoke.CoCancelCall(_thread, 0);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _done = true;
            }

            _timer.Dispose();
            _ = PInvoke.CoDisableCallCancellation(null);
        }
    }
}
