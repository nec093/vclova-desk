#!/system/bin/sh
# Points the Clova software (ai.clova.cdk.service) at the dummy servers on the PC, or back to the built-in defaults.
#   server_ctl.sh set <auth url> <cic url> [client id] [client secret]
#   server_ctl.sh default
#   server_ctl.sh status
#   server_ctl.sh seed        (boot time: from the kernel command line androidboot.emu_server=<url>)
# The same preferences are written by the "clovadevice://server_setting/10?..." scheme (which reboots afterwards).
# The authorization request reads them every time; the CIC connection reads them when the service starts.
P=/data/data/ai.clova.cdk.service/shared_prefs/Server.xml
case "$1" in
set)
    [ -n "$2" ] && [ -n "$3" ] || { echo "usage: server_ctl.sh set <auth url> <cic url> [client id] [client secret]"; exit 1; }
    {
        echo "<?xml version='1.0' encoding='utf-8' standalone='yes' ?>"
        echo "<map>"
        echo "    <string name=\"Type\">10</string>"
        echo "    <string name=\"cic\">$3</string>"
        echo "    <string name=\"auth\">$2</string>"
        echo "    <string name=\"client_id\">${4:-emu-client}</string>"
        echo "    <string name=\"client_secret_id\">${5:-emu-secret}</string>"
        echo "</map>"
    } > $P
    chown 1000:1000 $P
    chmod 660 $P
    chcon u:object_r:system_app_data_file:s0 $P
    echo "server settings written: auth=$2 cic=$3"
    ;;
default)
    rm -f $P
    echo "server settings removed (built-in defaults)"
    ;;
seed)
    # boot time (post-fs-data): point the Clova software at the dummy server given on the kernel command line
    # (run.ps1 -DummyServerUrl) unless settings exist already.  The app data directory may not exist yet after a
    # factory reset; the package manager adopts it (owner and mode are set below).
    url=$(getprop ro.boot.emu_server)
    [ -n "$url" ] || exit 0
    [ -f $P ] && exit 0
    D=/data/data/ai.clova.cdk.service
    mkdir -p $D/shared_prefs
    chown 1000:1000 $D $D/shared_prefs
    chmod 700 $D
    chmod 771 $D/shared_prefs
    chcon u:object_r:system_app_data_file:s0 $D $D/shared_prefs
    sh $0 set "$url" "$url" > /dev/null
    echo "emu: Clova servers set to $url" > /dev/kmsg
    ;;
status)
    if [ -f $P ]; then cat $P; else echo "built-in defaults (no $P)"; fi
    ;;
*)
    echo "usage: server_ctl.sh set <auth url> <cic url> [client id] [client secret] | default | seed | status"
    exit 1
    ;;
esac
