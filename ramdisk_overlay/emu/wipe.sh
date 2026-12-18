#!/system/bin/sh
# Factory reset requested by the host (run.ps1 -Wipe; init.emu.rc runs this at
# post-fs, before anything uses /data).  The kernel command line carries
#   androidboot.emu_wipe=<token>[,full]
# Everything on userdata and cache is deleted, like the real device's recovery
# does.  /data/dalvik-cache is kept unless ",full" is given: it only depends on
# the (unchanged) system partition, and rebuilding it takes more than 20
# minutes under emulation.
# The token makes the request one-shot: a reboot inside the guest shows the
# same command line again and must not wipe a second time.
w=$(getprop ro.boot.emu_wipe)
[ -n "$w" ] || exit 0
token=${w%%,*}
case "$token" in ""|*[!0-9A-Za-z]*) exit 0 ;; esac
grep -q " /data " /proc/mounts || { echo "emu: factory reset: /data is not mounted" > /dev/kmsg; exit 0; }
[ -e /data/.emu_wiped_$token ] && exit 0
keep=dalvik-cache
case "$w" in *,full) keep= ;; esac
for d in /data /cache; do
    grep -q " $d " /proc/mounts || continue
    for f in $d/* $d/.[!.]* $d/..?*; do
        [ -e "$f" ] || [ -L "$f" ] || continue
        n=${f##*/}
        [ "$n" = lost+found ] && continue
        [ "$d" = /data ] && [ -n "$keep" ] && [ "$n" = "$keep" ] && continue
        rm -rf "$f"
    done
done
: > /data/.emu_wiped_$token
chmod 600 /data/.emu_wiped_$token
sync
echo "emu: factory reset done (userdata and cache wiped${keep:+, $keep kept})" > /dev/kmsg
