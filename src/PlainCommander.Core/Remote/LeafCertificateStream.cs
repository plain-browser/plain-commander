using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FluentFTP;
using FluentFTP.Client.BaseClient;
using FluentFTP.GnuTLS;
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
/// </summary>
internal sealed class LeafCertificateStream : GnuTlsStream, IFtpStream
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public new void Init(
        BaseFtpClient client,
        string targetHost,
        Socket socket,
        CustomRemoteCertificateValidationCallback customRemoteCertificateValidation,
        bool isControl,
        IFtpStream controlConnStream,
        IFtpStreamConfig untypedConfig) =>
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
