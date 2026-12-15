using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;
using PlainCommander.Core.FileSystem;

namespace PlainCommander.Core.Operations;

/// <summary>
/// The Windows answers for <see cref="FastRecycleBin"/>. Each check errs towards the shell: when a setting cannot be
/// read, the drive is not used.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBinPlaces : IBinPlaces
{
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string SyncRoots = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly SecurityIdentifier? _user = WindowsIdentity.GetCurrent().User;

    public BinFolder? BinOf(string path)
    {
        try
        {
            return Find(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or InvalidOperationException)
        {
            return null;
        }
    }

    private BinFolder? Find(string path)
    {
        var root = Path.GetPathRoot(path);
        if (_user is null || root is not { Length: 3 } || root[1] != ':' || !char.IsAsciiLetter(root[0]) || Governed())
        {
            return null; // a share or device path, or the Recycle Bin set by Group Policy (the shell applies it)
        }

        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
            || VolumeGuid(root) is not { } volume)
        {
            return null; // also a SUBST drive: it has no volume of its own
        }

        using var settings = Registry.CurrentUser.OpenSubKey(BitBucket + volume);
        if (settings?.GetValue("MaxCapacity") is not int megabytes || megabytes <= 0
            || settings.GetValue("NukeOnDelete") is int nuke && nuke != 0)
        {
            return null; // never set up for this drive, or set to delete right away
        }

        var recycle = new DirectoryInfo(Path.Combine(root, "$Recycle.Bin"));
        var bin = new DirectoryInfo(Path.Combine(recycle.FullName, _user.Value));
        if (!bin.Exists || IsLink(recycle) || IsLink(bin) || !OwnedRightly(bin))
        {
            return null; // until Windows has made the folder, with its permissions, the shell does the first delete
        }

        return new BinFolder(bin.FullName, megabytes * 1024L * 1024L);
    }

    public bool IsSynced(string path)
    {
        var item = Path.TrimEndingDirectorySeparator(path);
        foreach (var root in SyncRootPaths())
        {
            var sync = Path.TrimEndingDirectorySeparator(root);
            if (Within(item, sync) || Within(sync, item))
            {
                return true; // inside a sync root, or holding one
            }
        }

        return false;
    }

    public void Moved(string original, string binned, bool folder)
    {
        SHChangeNotify(folder ? ShcneRmdir : ShcneDelete, ShcnfPath | ShcnfFlushNoWait, original, IntPtr.Zero);
        SHChangeNotify(folder ? ShcneMkdir : ShcneCreate, ShcnfPath | ShcnfFlushNoWait, binned, IntPtr.Zero);
        SHChangeNotify(ShcneUpdateDir, ShcnfPath | ShcnfFlushNoWait, Path.GetDirectoryName(binned)!, IntPtr.Zero);
    }

    private static bool Governed()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(Policies);
            if (key?.GetValue("NoRecycleFiles") is not null || key?.GetValue("RecycleBinSize") is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLink(DirectoryInfo folder) => (folder.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>The user's own bin, as Windows made it: owned by the user, the system or the administrators.</summary>
    private bool OwnedRightly(DirectoryInfo bin)
    {
        var owner = bin.GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner is SecurityIdentifier sid && (sid == _user || sid == LocalSystem || sid == Administrators);
    }

    /// <summary>"{guid}" of the volume mounted at "X:\", the name of its bin settings; null for a SUBST or mapped drive.</summary>
    private static string? VolumeGuid(string root)
    {
        var name = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(root, name, name.Length))
        {
            return null;
        }

        var text = new string(name).TrimEnd('\0'); // "\\?\Volume{guid}\"
        var open = text.IndexOf('{', StringComparison.Ordinal);
        var close = text.IndexOf('}', StringComparison.Ordinal);
        return open >= 0 && close > open ? text[open..(close + 1)] : null;
    }

    /// <summary>Every folder a sync client registered for this user (OneDrive, Dropbox, any Cloud Files provider).</summary>
    private List<string> SyncRootPaths()
    {
        var found = new List<string>();
        using (var manager = Registry.LocalMachine.OpenSubKey(SyncRoots))
        {
            foreach (var provider in manager?.GetSubKeyNames() ?? [])
            {
                using var roots = manager!.OpenSubKey(provider + @"\UserSyncRoots");
                if (roots?.GetValue(_user?.Value) is string path && path.Length > 0)
                {
                    found.Add(path);
                }
            }
        }

        found.AddRange(CloudFolders.Find().Select(static f => f.Path));
        return found;
    }

    private static bool Within(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private const uint ShcneCreate = 0x00000002;
    private const uint ShcneDelete = 0x00000004;
    private const uint ShcneMkdir = 0x00000008;
    private const uint ShcneRmdir = 0x00000010;
    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPath = 0x0005;
    private const uint ShcnfFlushNoWait = 0x3000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string item1, IntPtr item2);
}
