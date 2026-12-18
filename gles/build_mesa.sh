#!/bin/bash
# Cross-compile Mesa (software GLES 1.x / 2.0 only, softpipe) for the Clova Desk's Android 7.1.2.
# Runs in WSL.  Nothing from the device image is modified: the libraries it links against are copies
# (work/gles/devlibs) taken read-only from the system partition dump.
#
#   build_mesa.sh <arm|arm64> [mesa version, default 19.3.5]
#
# Layout (WSL):  ~/clova-desk-emu/gles/{ndk,src,aosp,work/<abi>,install/<abi>}
set -euo pipefail
ABI=${1:?usage: build_mesa.sh arm|arm64 [version]}
VER=${2:-19.3.5}
HERE="$(cd "$(dirname "$0")" && pwd)"
EMU="$(cd "$HERE/.." && pwd)"
G=~/clova-desk-emu/gles
NDK=$G/ndk/toolchains/llvm/prebuilt/linux-x86_64
SRC=$G/src/mesa-$VER
# meson and pkg-config do not cope with spaces in paths: work from copies in the WSL home
rm -rf $G/stubs $G/devlibs; mkdir -p $G
cp -r "$HERE/stubs" $G/stubs
cp -r "$EMU/work/gles/devlibs" $G/devlibs
HERE=$G
DEV=$G/devlibs/$ABI
case $ABI in
  arm)   TRIPLE=armv7a-linux-androideabi24; CPU_FAMILY=arm;     CPU=armv7;  LIBDIR=lib ;;
  arm64) TRIPLE=aarch64-linux-android24;    CPU_FAMILY=aarch64; CPU=armv8;  LIBDIR=lib64 ;;
  *) echo "unknown ABI $ABI"; exit 1 ;;
esac
CC=$NDK/bin/${TRIPLE}-clang
W=$G/work/$ABI-$VER
OUT=$G/install/$ABI-$VER
rm -rf $W/pc $W/stub; mkdir -p $W/pc $W/stub

# ---- libdrm replacement (no DRM device on this machine)
DRM_UAPI=$SRC/include/drm-uapi
$CC -O2 -fPIC -I$HERE/stubs -I$DRM_UAPI -c $HERE/stubs/libdrm_stub.c -o $W/stub/libdrm_stub.o
$NDK/bin/llvm-ar rcs $W/stub/libdrm.a $W/stub/libdrm_stub.o

# ---- pkg-config files for the things meson looks for
AOSP=$G/aosp
pc() {  # name version cflags libs
  printf 'Name: %s\nDescription: %s\nVersion: %s\nCflags: %s\nLibs: %s\n' "$1" "$1" "$2" "$3" "$4" > $W/pc/$1.pc
}
pc zlib    1.2.11  ""                                  "-lz"
pc expat   2.1.0   "-I$AOSP/expat"                "-L$DEV -lexpat"
pc libdrm  2.4.99  "-I$HERE/stubs -I$DRM_UAPI -I$AOSP/libdrm/include/drm"        "-L$W/stub -ldrm"
AOSP_INC="-I$AOSP/core-include -I$AOSP/libhardware -I$AOSP/core-libsync/include"
pc cutils    7.1.2 "$AOSP_INC" "-L$DEV -lcutils"
pc hardware  7.1.2 "$AOSP_INC" "-L$DEV -lhardware"
pc sync      7.1.2 "$AOSP_INC" "-L$DEV -lsync"

# ---- meson cross file
# system = linux: Mesa only builds its DRI / gallium state trackers for DRM-capable systems.  The Android EGL
# platform is still selected through -Dplatforms.  Bionic's ELF TLS is not usable before API 29, so the
# pthread fallback is forced further down.
cat > $W/cross.ini <<EOT
[binaries]
c = ['$CC']
cpp = ['$CC++']
ar = '$NDK/bin/llvm-ar'
strip = '$NDK/bin/llvm-strip'
pkg-config = 'pkg-config'

[host_machine]
system = 'linux'
cpu_family = '$CPU_FAMILY'
cpu = '$CPU'
endian = 'little'

[properties]
needs_exe_wrapper = true
pkg_config_libdir = '$W/pc'

[built-in options]
c_args = ['-fPIC', '-DANDROID', '-Wno-error', '-Wno-implicit-function-declaration', '-I$AOSP/core-include', '-I$AOSP/libhardware', '-I$AOSP/core-libsync/include']
cpp_args = ['-fPIC', '-DANDROID', '-Wno-error']
c_link_args = ['-Wl,-rpath,/system/$LIBDIR/egl', '-L$DEV']
cpp_link_args = ['-Wl,-rpath,/system/$LIBDIR/egl', '-L$DEV', '-static-libstdc++']
EOT

# always patch a pristine tree, so that the patches in patch_mesa.sh are the only changes
rm -rf $SRC; tar -C $G/src -xf "$EMU/downloads/mesa-$VER.tar.xz"
bash "$EMU/gles/patch_mesa.sh" $SRC
rm -rf $W/build
meson setup $W/build $SRC --cross-file $W/cross.ini --prefix=/system --libdir=$LIBDIR --buildtype=release \
  -Dplatforms=android,surfaceless -Dplatform-sdk-version=25 \
  -Dgallium-drivers=swrast -Ddri-drivers= -Dvulkan-drivers= \
  -Dllvm=false -Dshared-llvm=false -Dgallium-xa=false -Dgallium-nine=false \
  -Dopengl=true -Dgles1=true -Dgles2=true -Degl=true -Dglx=disabled -Dgbm=false -Dshared-glapi=true -Ddri3=false \
  -Degl-lib-suffix=_mesa -Dgles-lib-suffix=_mesa \
  -Ddri-drivers-path=/system/$LIBDIR/egl -Ddri-search-path=/system/$LIBDIR/egl \
  -Dbuild-tests=false -Dlibunwind=false -Dlmsensors=false -Dvalgrind=false -Dselinux=false -Dshader-cache=false \
  -Dgallium-vdpau=false -Dgallium-va=false -Dgallium-omx=disabled -Dgallium-opencl=disabled -Dosmesa=none \
  -Dtools=
ninja -k 0 -C $W/build
rm -rf $OUT; DESTDIR=$OUT meson install -C $W/build --no-rebuild
find $OUT -type f -o -type l | sort
