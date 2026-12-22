using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using PlainCommander.App.Services;
using PlainCommander.Core.Settings;

namespace PlainCommander.App;

/// <summary>
/// Our own entry point (DISABLE_XAML_GENERATED_MAIN) so the same exe can start as the elevated helper or as the shell
/// host, before any XAML exists. Otherwise it does what the generated Main does.
/// </summary>
public static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == ElevationService.Switch)
        {
            return ElevationService.RunHelper(args[1], args[2]);
        }

        if (args.Length == 2 && args[0] == ShellHostMain.Switch && int.TryParse(args[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appProcess))
        {
            return ShellHostMain.Run(appProcess); // the Windows context menu, in a process of its own
        }

        if (args.Length == 2 && args[0] == ActionsHostMain.Switch)
        {
            return ActionsHostMain.Run(); // the shell's own work (opening files, the Recycle Bin), in a process of its own
        }

        if (args.Length == 2 && args[0] == DetailsHostMain.Switch)
        {
            return DetailsHostMain.Run(); // file properties, in a process of their own
        }

        // Before App exists: it reads the settings already while its static members are set up.
        new SettingsStore(SettingsStore.DefaultPath).TakeOver(SettingsStore.FormerPackagePath);
        XamlCheckProcessRequirements();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    [LibraryImport("Microsoft.ui.xaml.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void XamlCheckProcessRequirements();
}
