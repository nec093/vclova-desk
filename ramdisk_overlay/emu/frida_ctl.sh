#!/system/bin/sh
# Enable/disable frida-gadget (TLS capture) for a Clova app.  ro.debuggable=1 lets wrap.<pkg> load an
# LD_PRELOAD wrapper into the app when it (re)starts; the gadget then runs /emu/frida_tls.js, which dials
# the host collector (tools/tls_capture.py on 10.0.3.2:9000).  No ptrace, so it works under emulation.
#   frida_ctl.sh on <pkg> | off <pkg> | status
case "$1" in
on)  [ -n "$2" ] || { echo "usage: frida_ctl.sh on <pkg>"; exit 1; }
     setprop wrap.$2 "/system/bin/sh /emu/gadget_wrap.sh"
     am force-stop "$2" 2>/dev/null
     echo "gadget enabled for $2 (reloads with the gadget on next start)";;
off) [ -n "$2" ] || { echo "usage: frida_ctl.sh off <pkg>"; exit 1; }
     setprop wrap.$2 ""
     am force-stop "$2" 2>/dev/null
     echo "gadget disabled for $2";;
status) getprop | grep 'wrap\.' || echo "(no wrap.* set)";;
*) echo "usage: frida_ctl.sh on|off <pkg> | status"; exit 1;;
esac
