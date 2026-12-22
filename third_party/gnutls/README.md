# GnuTLS 3.8.14 (libgnutls-30.dll)

Plain Commander speaks FTPS through GnuTLS, because servers such as vsftpd want the TLS session of the control
connection resumed on data connections, which .NET's `SslStream` cannot do. The NuGet package FluentFTP.GnuTLS brings
GnuTLS 3.8.0 (2023, x64 only). That version has known holes a server can reach, so its libraries are left out of the build
(`ExcludeAssets` in `PlainCommander.Core.csproj`) and the ones here are used. FluentFTP.GnuTLS insists on 3.8.0;
`LeafCertificateStream.PrepareLibrary` takes care of that.

`build.sh` downloads the sources, checks their digests and builds both libraries with llvm-mingw in a container. Two runs
gave the same bytes.

| File | SHA-256 |
|---|---|
| `x64/libgnutls-30.dll` | `dfb54af204c8f9ad496d5f4cb7bc0036c5532a962e508f85aaf11a5277f396e9` |
| `arm64/libgnutls-30.dll` | `efba100c91f604ea9536509b78e4cbef88447117fbfafc3698c0e6546cb37faf` |

| Source (unmodified) | Signature checked against | Signed by |
|---|---|---|
| GnuTLS 3.8.14 | keyring of www.gnutls.org | `E987AB7F7E89667776D05B3BB0E9DD20B29F1432` |
| Nettle 3.10.2, GMP 6.3.0 | GNU keyring | `343C2FF0FBEE5EC2EDBEF399F3599FF828C67298` |
| libtasn1 4.21.0 | GNU keyring | `B1D2BD1375BECB784CF4F8C4D73CF638C53C06BE` |

Left out, because an FTPS client does not use it: PKCS#11, TPM, certificate compression, IDN, SRP, heartbeat, the tools.
GnuTLS also reads a system-wide configuration file, by default `\etc\gnutls\config` on the current drive, which any user
of the computer could create; the path built in here cannot exist. The arm64 library uses no assembly code (the
assembly of these projects targets ELF systems), so it encrypts more slowly.

**Updating:** follow https://www.gnutls.org/security-new.html. Change the versions and digests in `build.sh` (check the
signatures first), run it, update this file, `License.txt`, `THIRD_PARTY_NOTICES.md` and the version expected by
`FtpsCertificateTests`.

Licenses: `License.txt`, which ships next to the program as `GnuTLS-License.txt`.
