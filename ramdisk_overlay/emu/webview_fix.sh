#!/system/bin/sh
# Service emu-webview (init.emu.rc, started when Android has booted).
#
# The system WebView (Chromium 52) aborts the whole app the first time a WebView
# is created: while starting up it creates a GLES 2 context just to read the
# driver strings, and the emulator only has the software GLES 1.x renderer
# ("failed to create a pbuffer surface for fetching driver strings").  WebView
# itself then draws in software, so nothing else needs that context.
#
# In gpu::CollectBasicGraphicsInfo() the call to the function that creates the
# context is replaced by "result = kCollectInfoNonFatalFailure" - one
# instruction in each of the two copies of libwebviewchromium.so inside
# webview.apk (32 and 64 bit, stored uncompressed).  As everywhere else the
# system partition is not modified: a patched copy is bind-mounted over the APK.
# This is done after boot on purpose, so that the package manager has scanned
# (and signature-checked) the original file.
A=/system/app/webview/webview.apk
D=/dev/emu
O=$D/webview.apk
O64=23547984      # arm64-v8a: bl <collect driver info>  ->  mov w0, #2
O32=76025678      # armeabi-v7a (Thumb): bl <collect driver info>  ->  movs r0, #2 ; nop
SIZE=106402250

# With the Mesa renderer (run.ps1 -Gles mesa) WebView gets its GLES 2 context and nothing needs to be patched.
[ "$(getprop emu.gles.mesa)" = 1 ] && exit 0
[ -f $A ] || exit 0
grep -q " $A " /proc/mounts && exit 0
[ "$(stat -c %s $A)" = $SIZE ] || { echo "emu: WebView: unexpected APK size, not patched" > /dev/kmsg; exit 0; }
c64=$(od -An -tx1 -j $O64 -N 4 $A)
c32=$(od -An -tx1 -j $O32 -N 4 $A)
case "$c64/$c32" in
*"8a fd ff 97"*/*"ff f7 97 fc"*) ;;
*) echo "emu: WebView: code signature mismatch, not patched ($c64/$c32)" > /dev/kmsg; exit 0 ;;
esac
# [0, O64) + patch + [O64+4, O32) + patch + [O32+4, end)
{
    dd if=$A bs=$O64 count=1 2>/dev/null
    printf '\100\000\200\122'
    dd if=$A bs=$O32 count=1 2>/dev/null | tail -c $((O32 - O64 - 4))
    printf '\002\040\000\277'
    tail -c +$((O32 + 5)) $A
} > $O
n64=$(od -An -tx1 -j $O64 -N 4 $O)
n32=$(od -An -tx1 -j $O32 -N 4 $O)
if [ "$(stat -c %s $O)" != $SIZE ]; then
    rm -f $O
    echo "emu: WebView: failed to build the patched APK" > /dev/kmsg
    exit 0
fi
case "$n64/$n32" in
*"40 00 80 52"*/*"02 20 00 bf"*) ;;
*) rm -f $O; echo "emu: WebView: patch not in place ($n64/$n32)" > /dev/kmsg; exit 0 ;;
esac
chmod 644 $O
touch -r $A $O
chcon u:object_r:system_file:s0 $O
if mount -o bind $O $A; then
    echo "emu: WebView: GPU driver probe disabled (patched copy of webview.apk mounted)" > /dev/kmsg
else
    rm -f $O
    echo "emu: WebView: bind mount failed" > /dev/kmsg
fi
