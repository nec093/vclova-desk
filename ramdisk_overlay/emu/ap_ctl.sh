#!/system/bin/sh
# Control of the virtual Wi-Fi access point (used by the manager GUI through the root shell).
#   ap_ctl.sh set <ssid hex> <psk: 64 hex digits | open>
#       change the access point now (run.ps1 passes the same values at the next boot)
#   ap_ctl.sh join
#       save the current access point as a known network on the Android side and
#       reconnect (what the Clova phone app would do during the real setup)
#   ap_ctl.sh forget <ssid hex>
#       remove a network from the ones saved on the Android side
#   ap_ctl.sh status
D=/dev/emu/ap
C=/data/misc/wifi/wpa_supplicant.conf

trim() {        # strip leading blanks
    l=$1
    while :; do
        case "$l" in " "*|"	"*) l=${l#?} ;; *) break ;; esac
    done
}

case "$1" in
set)
    case "$2" in ""|*[!0-9a-fA-F]*) echo "bad ssid (hex expected)"; exit 1 ;; esac
    if [ "$3" = open ]; then psk=; else psk=$3; fi
    case "$psk" in *[!0-9a-fA-F]*) echo "bad psk (hex expected)"; exit 1 ;; esac
    [ -z "$psk" ] || [ ${#psk} = 64 ] || { echo "bad psk (64 hex digits expected)"; exit 1; }
    echo "$2" > $D/ssid
    echo "$psk" > $D/psk
    setprop ctl.restart emu-ap
    if [ -n "$psk" ]; then sec=WPA2-PSK; else sec=open; fi
    echo "access point restarted: ssid=$(echo "$2" | xxd -r -p) security=$sec"
    ;;
join|forget)
    if [ "$1" = join ]; then
        ssid=$(cat $D/ssid)
        psk=$(cat $D/psk)
    else
        ssid=$2
        psk=
    fi
    case "$ssid" in ""|*[!0-9a-fA-F]*) echo "no SSID (hex expected)"; exit 1 ;; esac
    txt=$(echo "$ssid" | xxd -r -p)
    svc wifi disable
    n=0
    while [ "$(getprop init.svc.p2p_supplicant)" = running ] && [ $n -lt 20 ]; do sleep 1; n=$((n + 1)); done
    sleep 1
    [ -f $C ] || cat /system/etc/wifi/wpa_supplicant.conf > $C
    # drop the entries for this SSID ...
    inb=0
    blk=
    while IFS= read -r line || [ -n "$line" ]; do
        if [ $inb = 0 ]; then
            case "$line" in
            "network={"*) inb=1; blk=$line; drop=0 ;;
            *) printf '%s\n' "$line" ;;
            esac
        else
            blk="$blk
$line"
            trim "$line"
            if [ "$l" = "ssid=$ssid" ] || [ "$l" = "ssid=\"$txt\"" ]; then drop=1; fi
            case "$l" in "}"*) [ $drop = 1 ] || printf '%s\n' "$blk"; inb=0 ;; esac
        fi
    done < $C > $D/conf.new
    # ... and, for "join", append the current access point
    if [ "$1" = join ]; then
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
            echo "	priority=5"
            echo "}"
        } >> $D/conf.new
    fi
    cat $D/conf.new > $C
    rm -f $D/conf.new
    chown 1010:1010 $C
    chmod 660 $C
    restorecon $C
    svc wifi enable
    if [ "$1" = join ]; then
        echo "saved \"$txt\" on the Android side, Wi-Fi restarted"
    else
        echo "removed \"$txt\" from the networks saved on the Android side, Wi-Fi restarted"
    fi
    ;;
status)
    echo "access point: ssid=\"$(cat $D/ssid 2>/dev/null | xxd -r -p)\" security=$([ -s $D/psk ] && echo WPA2-PSK || echo open)"
    echo "daemon=$(getprop init.svc.emu-ap) emuap0=$(cat /sys/class/net/emuap0/operstate 2>/dev/null) lan_carrier=$(cat /sys/class/net/emuwl0/carrier 2>/dev/null)"
    ;;
*)
    echo "usage: ap_ctl.sh set <ssid hex> <psk hex|open> | join | forget <ssid hex> | status"
    exit 1
    ;;
esac
