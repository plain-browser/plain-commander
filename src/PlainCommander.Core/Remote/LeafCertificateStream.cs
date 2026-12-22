using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FluentFTP;
using FluentFTP.Client.BaseClient;
using FluentFTP.GnuTLS;
using FluentFTP.GnuTLS.Enums;
using FluentFTP.Streams;
using Serilog;

namespace PlainCommander.Core.Remote;

/// <summary>
/// The GnuTLS stream, with the server's own certificate handed to the validation event. FluentFTP.GnuTLS 1.0.40 hands
/// over the last certificate of the list the server sent. Only the first one is proven to belong to the server (the
/// handshake is signed with its key); the rest is whatever the server chose to send, so an impostor could append the
/// certificate the user trusts and match its remembered fingerprint.
/// The library keeps the session to itself, so the list is read through reflection; when that stops working (an updated
/// library) the connection is refused, never accepted unchecked.
/// It also gets the library to work with the GnuTLS in third_party/gnutls: on Windows it insists on the 3.8.0 it was
/// published with, which has known holes. It compares the versions only while it counts no stream in use, so its
/// one-time setup is done here instead and counted as a stream that never ends.
/// </summary>
internal sealed class LeafCertificateStream : GnuTlsStream, IFtpStream
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Lazy<bool> Library = new(PrepareLibrary);

    public new void Init(
        BaseFtpClient client,
        string targetHost,
        Socket socket,
        CustomRemoteCertificateValidationCallback customRemoteCertificateValidation,
        bool isControl,
        IFtpStream controlConnStream,
        IFtpStreamConfig untypedConfig)
    {
        _ = Library.Value;
        base.Init(
            client,
            targetHost,
            socket,
            (session, _, chain, errors) =>
            {
                using var leaf = ServerCertificate(session);
                return leaf is not null && customRemoteCertificateValidation(session, leaf, chain, errors);
            },
            isControl,
            controlConnStream,
            untypedConfig);
    }

    /// <summary>
    /// The setup GnuTlsInternalStream does for its first stream, without the comparison of versions. Whatever is
    /// missing here (an updated library) only leaves that comparison in place, and the connection fails with its message.
    /// </summary>
    private static bool PrepareLibrary()
    {
        var assembly = typeof(GnuTlsStream).Assembly;
        var stream = assembly.GetType("FluentFTP.GnuTLS.GnuTlsInternalStream");
        var logging = assembly.GetType("FluentFTP.GnuTLS.Core.Logging")?.GetMethod("InitLogging", Members);
        var globalInit = assembly.GetType("FluentFTP.GnuTLS.Core.GnuTls")?.GetMethod("GnuTlsGlobalInit", Members);
        var count = stream?.GetField("streamUseCount", Members);
        var gate = stream?.GetField("initLock", Members)?.GetValue(null);
        if (logging is null || globalInit is null || count is null || gate is null)
        {
            Log.Error("FTPS: FluentFTP.GnuTLS has changed; its own setup is used");
            return false;
        }

        lock (gate)
        {
            // no callback: messages of the library are not logged; the queue is the one it adds to its exceptions
            logging.Invoke(null, Members | BindingFlags.DoNotWrapExceptions, null, [null, 0, GnuMessage.None, 50], null);
            globalInit.Invoke(null, Members | BindingFlags.DoNotWrapExceptions, null, null, null);
            count.SetValue(null, (int)count.GetValue(null)! + 1);
        }

        return true;
    }

    /// <summary>The first certificate of the server's list; null when it cannot be read.</summary>
    private static X509Certificate2? ServerCertificate(object stream)
    {
        try
        {
            var session = stream.GetType().GetField("sess", Members)?.GetValue(stream);
            var getPeers = stream.GetType().Assembly.GetType("FluentFTP.GnuTLS.Core.GnuTls")?.GetMethod("GnuTlsCertificateGetPeers", Members);
            object?[] arguments = [session, 0u];
            if (session is null || getPeers?.Invoke(null, arguments) is not Array { Length: > 0 } list || arguments[1] is not > 0u)
            {
                Log.Error("FTPS: the server's certificate cannot be read; connection refused");
                return null;
            }

            var first = list.GetValue(0)!;
            var data = (IntPtr)first.GetType().GetField("ptr", Members)!.GetValue(first)!;
            var size = (uint)(ulong)first.GetType().GetField("size", Members)!.GetValue(first)!; // an unsigned int in GnuTLS
            var der = new byte[size];
            Marshal.Copy(data, der, 0, der.Length);
            return X509CertificateLoader.LoadCertificate(der);
        }
        catch (Exception ex) when (ex is TargetInvocationException or CryptographicException or InvalidCastException or ArgumentException or NullReferenceException or OverflowException)
        {
            Log.Error(ex, "FTPS: the server's certificate cannot be read; connection refused");
            return null;
        }
    }
}
