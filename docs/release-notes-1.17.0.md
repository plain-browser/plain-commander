**Shell extensions can no longer take Plain Commander down.** Windows loads other companies' code into whatever program shows a right-click menu, reads a photo's size or opens a file: archivers, antivirus, cloud clients, codecs, Office. When one of them hung, the window froze; when one crashed, so did Plain Commander. Now that work runs in helper processes of the same program (`PlainCommander.exe --shell-host`, `--details-host`, `--actions-host`):

- **The right-click menu** (also Shift+F10 and the menu key) is the real Windows menu, built and shown by a helper. If an extension takes more than 20 seconds to answer, the helper is ended and the status bar says so; the next click gets a new one. Properties, an archiver's dialog or a Copy keep working: the helper stays until their windows are closed.
- **The detail column** (image size, photo date, duration, version) and sorting by it read file properties in a helper, about 10% slower than before. A file whose handler hangs is skipped, not asked again.
- **Enter on a file and the Recycle Bin's own engine** (used for items the fast Recycle Bin does not take) run in a helper. Cancelling a delete the shell is stuck on now works.

If a helper gives you trouble, `"shellHost": false` in `settings.json` goes back to doing everything in the main process.

Install from GitHub: download the MSIX and PlainCommander-dev.cer, trust the certificate once, then open the MSIX. The Microsoft Store version (https://apps.microsoft.com/detail/9NJMJ1VQ1X87) updates by itself once the submission is certified.
