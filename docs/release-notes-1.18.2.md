**Security release: please update if you use FTPS.** The other protocols are not affected.

- **FTPS now uses GnuTLS 3.8.14** instead of 3.8.0 from 2023. The old version had known security holes: a malicious server, or someone intercepting the connection, could crash the program with a crafted certificate, and in some cases a certificate could be accepted for a server name it was not issued for. The new library is built from the official sources by a script in the repository (`third_party/gnutls`).
- **ARM64 (Microsoft Store):** the package contained the FTPS library for x64 only, so FTPS most likely did not work there. It now has its own. We have no ARM64 computer to test it on; if FTPS fails for you, please open an issue.

If you are updating from 1.18.0 or earlier, please also read the [notes of 1.18.1](https://github.com/plain-browser/plain-commander/releases/tag/v1.18.1), which fixed several other security problems.

Install from GitHub: download the MSIX and PlainCommander-dev.cer, trust the certificate once, then open the MSIX. The Microsoft Store version (https://apps.microsoft.com/detail/9NJMJ1VQ1X87) updates by itself once the submission is certified.
