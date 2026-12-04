# 7-Zip 26.06 (7z.dll)

Plain Commander reads and writes archives through 7-Zip's `7z.dll` (7z, rar, iso, cab, msi, wim, vhd, …).
The files here are the unmodified libraries from the official 7-Zip 26.06 release (2026-11-07):

| File | Taken from | SHA-256 of the source package |
|---|---|---|
| `x64/7z.dll` | `7z2606-x64.msi` (administrative install, `Files\7-Zip\7z.dll`) | `6dc822569e777d9a3ecd5ffcbc22b55600af87e6c5d9810a64e8566cf5a4af9f` |
| `arm64/7z.dll` | `7z2606-arm64.exe` (extracted with 7-Zip) | `036a00d478ef81f4b4b85fb37b0f934d558341f3f51aa7d36d2a26454740e625` |

Packages downloaded from https://www.7-zip.org/a/ and checked against the digests published with the
GitHub release https://github.com/ip7z/7zip/releases/tag/26.06.

SHA-256 of the libraries: x64 `500db9eb17f3c21b729ba41dd02ecfe1823da05028c7e4ba129084cc74cc364e`,
arm64 `61812c2d4ab562c23d1ab0f39d8e591fe5bbf3bf80318652f5bc3e4e9e0c6611`.

License: GNU LGPL with the unRAR restriction, BSD 3-clause and BSD 2-clause for parts; see `License.txt`,
which ships next to the program as `7-Zip-License.txt`. Source code: https://www.7-zip.org/.
