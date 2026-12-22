using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using PlainCommander.Core.Remote;
using Xunit;
using TlsCertificate = Org.BouncyCastle.Tls.Certificate;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;
using HashAlgorithm = Org.BouncyCastle.Tls.HashAlgorithm;

namespace PlainCommander.Core.Tests.Remote;

/// <summary>
/// Which certificate of an FTPS server the user is asked about and the fingerprint is remembered for. The server here
/// speaks just enough FTP for a login and sends whatever list of certificates the test gives it.
/// </summary>
public sealed class FtpsCertificateTests
{
    private const string Password = "test-password";

    [Fact]
    public async Task An_impostor_who_appends_the_trusted_certificate_is_refused()
    {
        SkipWithoutGnuTls();
        using var real = new Identity("real.example");
        using var impostor = new Identity("impostor.example");
        var trusted = Fingerprint(real);

        var (connected, seen, commands) = await LoginAsync(impostor, [impostor, real], i => i.Fingerprint == trusted);

        connected.Should().BeFalse();
        seen.Should().Equal(Fingerprint(impostor));
        commands.Should().NotContain(c => c.StartsWith("USER", StringComparison.Ordinal) || c.StartsWith("PASS", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a server that sends its issuer along: still its own certificate counts
    public async Task The_trusted_server_logs_in(bool withIssuer)
    {
        SkipWithoutGnuTls();
        using var real = new Identity("real.example");
        using var issuer = new Identity("issuer.example");
        var trusted = Fingerprint(real);

        var (connected, seen, commands) = await LoginAsync(real, withIssuer ? [real, issuer] : [real], i => i.Fingerprint == trusted);

        connected.Should().BeTrue();
        seen.Should().Equal(trusted);
        commands.Should().Contain("PASS " + Password);
    }

    [Fact]
    public void Windows_uses_the_GnuTLS_of_this_repository()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere the system's GnuTLS is used.");
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libgnutls-30.dll"));
        var checkVersion = Marshal.GetDelegateForFunctionPointer<CheckVersion>(NativeLibrary.GetExport(library, "gnutls_check_version"));

        Marshal.PtrToStringAnsi(checkVersion(IntPtr.Zero)).Should().Be("3.8.14");
        Directory.GetFiles(AppContext.BaseDirectory, "libnettle*.dll").Should().BeEmpty("the package's own GnuTLS 3.8.0 must not come along");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CheckVersion(IntPtr required);

    private static void SkipWithoutGnuTls()
    {
        // On Windows the library is in third_party/gnutls; elsewhere the system's is used.
        if (!OperatingSystem.IsWindows() && !NativeLibrary.TryLoad("libgnutls.so.30", out _))
        {
            Assert.Skip("GnuTLS is not installed.");
        }
    }

    private static string Fingerprint(Identity identity) => "SHA256:" + Convert.ToHexString(SHA256.HashData(identity.Certificate.RawData));

    private static async Task<(bool Connected, List<string> Seen, List<string> Commands)> LoginAsync(Identity key, Identity[] sent, Func<HostIdentity, bool> trust)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var commands = new List<string>();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(stop.Token);
            socket.ReceiveTimeout = 20_000;
            try
            {
                Serve(socket.GetStream(), key, sent, commands);
            }
            catch (IOException)
            {
                // the client refused the certificate and hung up
            }
        });

        var seen = new List<string>();
        var site = new RemoteSite { Protocol = RemoteProtocol.Ftps, Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, User = "tester" };
        var connected = false;
        await using (var client = RemoteConnections.CreateClient(site, new RemoteCredentials(Password), identity =>
        {
            seen.Add(identity.Fingerprint);
            return trust(identity);
        }))
        {
            try
            {
                await client.ConnectAsync(stop.Token);
                connected = client.IsConnected;
            }
            catch (RemoteException ex)
            {
                ex.IsUntrusted.Should().BeTrue(ex.Message);
            }
        }

        listener.Stop();
        await server.WaitAsync(TimeSpan.FromSeconds(25), CancellationToken.None);
        return (connected, seen, commands);
    }

    private static void Serve(Stream stream, Identity key, Identity[] sent, List<string> commands)
    {
        Reply(stream, "220 ready");
        while (ReadLine(stream) is { } line)
        {
            commands.Add(line);
            switch (line.Split(' ')[0].ToUpperInvariant())
            {
                case "AUTH":
                    Reply(stream, "234 go on");
                    var tls = new TlsServerProtocol(stream);
                    tls.Accept(new Server(key, sent));
                    stream = tls.Stream;
                    break;
                case "USER":
                    Reply(stream, "331 password");
                    break;
                case "PASS":
                    Reply(stream, "230 logged in");
                    break;
                case "PWD":
                    Reply(stream, "257 \"/\"");
                    break;
                case "QUIT":
                    Reply(stream, "221 bye");
                    return;
                default:
                    Reply(stream, "200 ok");
                    break;
            }
        }
    }

    private static void Reply(Stream stream, string text)
    {
        stream.Write(Encoding.ASCII.GetBytes(text + "\r\n"));
        stream.Flush();
    }

    private static string? ReadLine(Stream stream)
    {
        var line = new StringBuilder();
        for (int b; (b = stream.ReadByte()) >= 0;)
        {
            if (b == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)b);
        }

        return null;
    }

    private sealed class Identity : IDisposable
    {
        public Identity(string name)
        {
            Key = RSA.Create(2048);
            Certificate = new CertificateRequest("CN=" + name, Key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        }

        public RSA Key { get; }

        public X509Certificate2 Certificate { get; }

        public void Dispose()
        {
            Certificate.Dispose();
            Key.Dispose();
        }
    }

    /// <summary>TLS 1.2 with the given key and list of certificates; nothing checks that they belong together.</summary>
    private sealed class Server(Identity key, Identity[] sent) : DefaultTlsServer(new BcTlsCrypto(new SecureRandom()))
    {
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        protected override int[] GetSupportedCipherSuites() => [CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256];

        protected override TlsCredentialedSigner GetRsaSignerCredentials()
        {
            var crypto = (BcTlsCrypto)Crypto;
            var list = new TlsCertificate([.. sent.Select(s => crypto.CreateCertificate(s.Certificate.RawData))]);
            return new BcDefaultTlsCredentialedSigner(
                new TlsCryptoParameters(m_context),
                crypto,
                DotNetUtilities.GetRsaKeyPair(key.Key).Private,
                list,
                SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.rsa));
        }
    }
}
