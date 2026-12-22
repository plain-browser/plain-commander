**Security release: please update.** A review of Plain Commander found the problems below. All earlier versions should be considered affected.

- **Synchronizing with a server** (Shift+F2) could write outside the chosen folder: a malicious server could list a file named like `..\..\file`, and its content would replace a file elsewhere on your disk. Such names are now reported as errors and nothing is read or written there.
- **FTPS certificates:** the program checked and remembered the last certificate in the list a server sent, which someone intercepting the connection could choose. It now checks the server's own certificate.
- **Command line and F4** could start a `cmd.exe` or an editor planted in the folder you were viewing. Programs given by name alone are now looked up in the Windows folders and in PATH, never in the open folder.
- **Archives:** a small zip with thousands of nested folders could close the program; there is now a limit of 1000 levels. An entry named like `doc.txt:x` was unpacked into a hidden NTFS stream; it now becomes a visible `doc.txt_x`.
- **Files unpacked from a downloaded archive** (or a downloaded `.pce` file) now keep the Windows "from the internet" mark, so SmartScreen and Office's Protected View see them as they would after unpacking with Explorer. Files downloaded from FTP, SFTP and S3 servers are not marked.
- **Verify checksums** no longer opens files on other computers named in a checksum file, which could send that computer proof of your Windows login.

**After the update** an FTPS server whose certificate you accepted by hand may be reported once as having a changed certificate, if it sends more than one. Compare the fingerprint with the one from the server's administrator before you accept it.

Install from GitHub: download the MSIX and PlainCommander-dev.cer, trust the certificate once, then open the MSIX. The Microsoft Store version (https://apps.microsoft.com/detail/9NJMJ1VQ1X87) updates by itself once the submission is certified.
