#!/system/bin/sh
# Run once by init (init.emu.rc, post-fs-data), Wi-Fi mode only.
# Saves the access point of the virtual Wi-Fi (see /emu/ap_run.sh; by default
# the open network "ClovaEmu") as a known network, so that Android joins it by
# itself as soon as Wi-Fi is on.  The Clova setup screen cannot do this in the
# emulator (it needs the phone app).  Remove /data/misc/wifi/.emu_seeded to
# run it again; later changes of the access point are saved with
# "/emu/ap_ctl.sh join" (or entered in Android's Wi-Fi settings).
[ "$(getprop emu.net)" = wifi ] || exit 0
W=/data/misc/wifi
[ -e $W/.emu_seeded ] && exit 0
[ -d $W ] || exit 0
P=/sys/module/emuhwsim/parameters
ssid=$(cat $P/ap_ssid 2>/dev/null)
psk=$(cat $P/ap_psk 2>/dev/null)
case "$ssid" in ""|*[!0-9a-fA-F]*) exit 0 ;; esac
txt=$(echo "$ssid" | xxd -r -p)
C=$W/wpa_supplicant.conf
if [ ! -f $C ]; then
    cat /system/etc/wifi/wpa_supplicant.conf > $C || exit 0
fi
if ! grep -q -F -e "ssid=$ssid" -e "ssid=\"$txt\"" $C; then
    {
        echo
        echo "network={"
        echo "	ssid=$ssid"
        if [ ${#psk} = 64 ]; then
            echo "	key_mgmt=WPA-PSK"
            echo "	psk=$psk"
        else
            echo "	key_mgmt=NONE"
        fi
        echo "	priority=1"
        echo "}"
    } >> $C
fi
chown 1010:1010 $C      # wifi:wifi
chmod 660 $C
restorecon $C
touch $W/.emu_seeded
echo "emu: saved Wi-Fi network \"$txt\"" > /dev/kmsg
