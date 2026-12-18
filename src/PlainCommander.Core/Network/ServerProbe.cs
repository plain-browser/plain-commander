using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PlainCommander.Core.Network;

/// <summary>What a quick look at a file server found.</summary>
public enum ServerReach
{
    /// <summary>Not a network path, or no way to tell (slow name resolution, a WSL or WebDAV path): wait for the listing.</summary>
    Unknown,

    /// <summary>The server accepted a connection on the file sharing port.</summary>
    Up,

    /// <summary>The server refused or did not answer: Windows would only say so after its own timeout, 20–60 s later.</summary>
    Down,
}

/// <summary>
/// Tells within a second or two whether the server behind a network path is there. A sleeping NAS or a dropped VPN
/// makes Windows wait 20–60 s before a listing fails; a TCP connection to port 445 (SMB) answers much sooner. Only a
/// clear "no" counts: when the name does not resolve in time, the answer is <see cref="ServerReach.Unknown"/> and the
/// listing is waited for as before. Nothing touches the network until a network folder is opened.
/// </summary>
public sealed class ServerProbe
{
    /// <summary>The probe the app uses; answers are cached per server.</summary>
    public static ServerProbe Shared { get; } = new();

    private readonly ConcurrentDictionary<string, (ServerReach Reach, DateTime At)> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPAddress, CancellationToken, Task> _connect;
    private readonly Func<DateTime> _clock;

    public ServerProbe(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPAddress, CancellationToken, Task>? connect = null,
        Func<DateTime>? utcNow = null)
    {
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _connect = connect ?? ConnectAsync;
        _clock = utcNow ?? (static () => DateTime.UtcNow);
    }

    /// <summary>How long name resolution may take before the answer is "can't tell".</summary>
    public TimeSpan ResolveBudget { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a connection to one address may take.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>A server seen up is not asked again for this long: both panels refreshing at once share one connection.</summary>
    public TimeSpan UpFor { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>A server seen down is asked again after this long, so one that comes back is noticed soon.</summary>
    public TimeSpan DownFor { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The SMB server behind <paramref name="path"/>: "\\nas\share\…", "net://nas" or a drive mapped to a share; null
    /// for local paths and for servers that are not reached over TCP (WSL, WebDAV).
    /// </summary>
    public static string? ServerOf(string? path)
    {
        var server = NetworkPath.UncServer(path) ?? NetworkPath.ServerOf(path ?? string.Empty) ?? MappedServer(path);
        if (string.IsNullOrEmpty(server) || server.Contains('@', StringComparison.Ordinal)
            || server.Equals("wsl.localhost", StringComparison.OrdinalIgnoreCase) || server.Equals("wsl$", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return server;
    }

    public async Task<ServerReach> ReachAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (ServerOf(path) is not { } server)
        {
            return ServerReach.Unknown;
        }

        if (_answers.TryGetValue(server, out var known) && _clock() - known.At < (known.Reach == ServerReach.Up ? UpFor : DownFor))
        {
            return known.Reach;
        }

        var reach = await ProbeAsync(server, cancellationToken).ConfigureAwait(false);
        if (reach != ServerReach.Unknown)
        {
            _answers[server] = (reach, _clock());
        }

        return reach;
    }


    private async Task<ServerReach> ProbeAsync(string server, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(server.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ResolveBudget);
            try
            {
                addresses = await _resolve(server, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException && !cancellationToken.IsCancellationRequested)
            {
                return ServerReach.Unknown; // Windows may still find it (NetBIOS, a hosts file it reads differently)
            }
        }

        if (addresses.Length == 0)
        {
            return ServerReach.Unknown;
        }

        var attempts = addresses.Select(a => TryConnectAsync(a, cancellationToken)).ToList();
        while (attempts.Count > 0)
        {
            var done = await Task.WhenAny(attempts).ConfigureAwait(false);
            if (await done.ConfigureAwait(false))
            {
                return ServerReach.Up;
            }

            attempts.Remove(done);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ServerReach.Down;
    }

    private async Task<bool> TryConnectAsync(IPAddress address, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectTimeout);
        try
        {
            await _connect(address, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private static async Task ConnectAsync(IPAddress address, CancellationToken cancellationToken)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(new IPEndPoint(address, 445), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>"Z:\…" on a drive mapped to "\\nas\share": "nas". Asks the redirector only, never the server.</summary>
    private static string? MappedServer(string? path)
    {
        if (!OperatingSystem.IsWindows() || path is not { Length: >= 2 } || path[1] != ':' || !char.IsAsciiLetter(path[0]))
        {
            return null;
        }

        var drive = path[..2];
        if (GetDriveTypeW(drive + "\\") != DriveRemote)
        {
            return null;
        }

        var length = 512;
        var target = new char[length];
        return WNetGetConnectionW(drive, target, ref length) == 0 ? NetworkPath.UncServer(new string(target).TrimEnd('\0')) : null;
    }

    private const uint DriveRemote = 4;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string localName, [Out] char[] remoteName, ref int length);
}
