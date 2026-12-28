**Faster work with many small files, a faster start, and two fixes.**

- **Small files are copied, deleted and uploaded faster.** In our measurements on a test computer: copying 5000 small files from 50 folders took 3–4 s instead of 10 s, deleting them permanently under 1 s instead of 2.3 s, and uploading 200 small files to a local FTP server 2 s instead of 23 s. Copying one single big folder takes as long as before.
- **Text search** reads several files at once (about 1 s instead of 4 s for 6000 files). Results may appear in a different order.
- **The program opens sooner:** about 1.25 s instead of 1.65 s on the same computer. For this the package is bigger: about 100 MB instead of 78 MB.
- **Fixed: comparing by content** skipped files with the same size and date. Now their content is compared too. If one side is a server, those files have to be downloaded, so the comparison takes longer.
- **Fixed: a panel did not refresh** while something kept writing to the folder (a log, a download). Now it refreshes at least every 2 seconds.

The setting for parallel copying now also covers deleting and text search; on a spinning disk set it to 1. A copy that you cancel may leave empty folders at the target.

Install from GitHub: download the MSIX and PlainCommander-dev.cer, trust the certificate once, then open the MSIX. The Microsoft Store version (https://apps.microsoft.com/detail/9NJMJ1VQ1X87) updates by itself once the submission is certified.
