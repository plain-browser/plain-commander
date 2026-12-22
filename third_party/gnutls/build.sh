#!/usr/bin/env bash
# Builds libgnutls-30.dll for x64 and arm64 from the released sources, in a container (Linux or WSL with Docker):
#   bash third_party/gnutls/build.sh [work folder]
# Everything GnuTLS needs is linked into the one file. Left out: whatever an FTPS client does not use (PKCS#11, TPM,
# certificate compression, IDN, SRP, the tools) and with it the code and the lookups on disk that come along.
# The versions and digests are below; the signatures of the sources were checked when they were chosen (README.md).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
gnutls=3.8.14 nettle=3.10.2 tasn1=4.21.0 gmp=6.3.0 toolchain=llvm-mingw-20261215-ucrt-ubuntu-22.04-x86_64
image=ubuntu:24.04

if [[ ${1:-} != --inside ]]; then
  work=${1:-$(mktemp -d)}
  mkdir -p "$work/dist"
  fetch() { # url sha256
    local file="$work/dist/${1##*/}"
    [[ -f $file ]] || curl -fsSL -o "$file" "$1"
    echo "$2  $file" | sha256sum -c -
  }
  fetch https://www.gnupg.org/ftp/gcrypt/gnutls/v3.8/gnutls-$gnutls.tar.xz 7e2d258071f5db9620aa7ff34259331d004f7beafa3eb18560cfaf60acfbf02a
  fetch https://ftp.gnu.org/gnu/nettle/nettle-$nettle.tar.gz fe9ff51cb1f2abb5e65a6b8c10a92da0ab5ab6eaf26e7fc2b675c45f1fb519b5
  fetch https://ftp.gnu.org/gnu/libtasn1/libtasn1-$tasn1.tar.gz 1d8a444a223cc5464240777346e125de51d8e6abf0b8bac742ac84609167dc87
  fetch https://ftp.gnu.org/gnu/gmp/gmp-$gmp.tar.xz a3c2b80201b89e68616f4ad30bc66aee4927c3ce50e33929ca819d5c43538898
  fetch https://github.com/mstorsjo/llvm-mingw/releases/download/20261215/$toolchain.tar.xz 7f4e94c4c3a22644d55d161c15c3c0cb4aae2373a83af87e460bb8c0af7058be
  docker run --rm --cpus 8 --memory 6g -v "$here/build.sh:/build.sh:ro" -v "$work/dist:/dist:ro" -v "$work:/work" $image bash /build.sh --inside
  for arch in x64 arm64; do install -D -m 644 "$work/out/$arch/libgnutls-30.dll" "$here/$arch/libgnutls-30.dll"; done
  sha256sum "$here"/*/libgnutls-30.dll
  exit
fi

export DEBIAN_FRONTEND=noninteractive
apt-get -qq update >/dev/null
apt-get -qq install -y --no-install-recommends make m4 gcc libc6-dev xz-utils pkg-config python3 file >/dev/null
mkdir -p /opt/toolchain /work/out
tar -xf /dist/$toolchain.tar.xz -C /opt/toolchain --strip-components 1
export PATH=/opt/toolchain/bin:$PATH SOURCE_DATE_EPOCH=1763424000

build() { # arch triplet
  local arch=$1 host=$2 src=/tmp/$1 prefix=/tmp/$1/prefix
  mkdir -p "$src" "$prefix"
  for archive in gmp-$gmp.tar.xz nettle-$nettle.tar.gz libtasn1-$tasn1.tar.gz gnutls-$gnutls.tar.xz; do tar -xf /dist/$archive -C "$src"; done
  local common=(--host="$host" --prefix="$prefix" --disable-dependency-tracking)
  export CFLAGS="-O2 -g0 -fstack-protector-strong -ffile-prefix-map=$src=." CPPFLAGS="-I$prefix/include" LDFLAGS="-L$prefix/lib"
  export PKG_CONFIG_LIBDIR=$prefix/lib/pkgconfig PKG_CONFIG_PATH= CC_FOR_BUILD=gcc
  # The arm64 assembly of these libraries is written for ELF systems.
  local gmp_asm=() nettle_asm=() gnutls_asm=()
  if [[ $arch == arm64 ]]; then gmp_asm=(--disable-assembly) nettle_asm=(--disable-assembler) gnutls_asm=(--disable-hardware-acceleration)
  else gmp_asm=(--enable-fat) nettle_asm=(--enable-fat); fi
  (cd "$src/gmp-$gmp" && ./configure "${common[@]}" --enable-static --disable-shared --with-pic "${gmp_asm[@]}" && make -j4 && make install)
  (cd "$src/nettle-$nettle" && ./configure "${common[@]}" --enable-static --disable-shared --disable-documentation --disable-openssl --libdir="$prefix/lib" "${nettle_asm[@]}" && make -j4 && make install)
  (cd "$src/libtasn1-$tasn1" && ./configure "${common[@]}" --enable-static --disable-shared --disable-doc && make -j4 && make install)
  # errno.h: record.c uses EAGAIN without it, which only shows with this compiler.
  # The system priority file: a path that cannot exist, because C:\etc could be created by any user of the computer.
  (cd "$src/gnutls-$gnutls" && lt_cv_deplibs_check_method=pass_all ./configure "${common[@]}" "${gnutls_asm[@]}" \
      --enable-shared --disable-static --disable-doc --disable-tools --disable-cxx --disable-tests --disable-nls --disable-libdane \
      --without-p11-kit --without-idn --without-tpm --without-tpm2 --without-zlib --without-brotli --without-zstd \
      --disable-heartbeat-support --disable-srp-authentication --disable-dtls-srtp-support --disable-padlock \
      --with-included-unistring --with-system-priority-file='?:/none' \
    && make -j4 CFLAGS="$CFLAGS -include errno.h" LDFLAGS="$LDFLAGS -Wc,-static -Wl,--no-insert-timestamp")
  mkdir -p "/work/out/$arch"
  $host-strip -o "/work/out/$arch/libgnutls-30.dll" "$src/gnutls-$gnutls/lib/.libs/libgnutls-30.dll"
}

build x64 x86_64-w64-mingw32 >/work/out/x64.log 2>&1 & x64=$!
build arm64 aarch64-w64-mingw32 >/work/out/arm64.log 2>&1 & arm64=$!
wait $x64 || { tail -40 /work/out/x64.log; exit 1; }
wait $arm64 || { tail -40 /work/out/arm64.log; exit 1; }
chmod -R a+rwX /work/out
