#!/system/bin/sh
# Loaded into a Clova app via wrap.<pkg> (needs ro.debuggable=1).  Sets the gadget as LD_PRELOAD and
# points it at its config, then exec's the real app process.  No ptrace -> works under TCG.
export LD_PRELOAD=/emu/frida-gadget.so
export FRIDA_GADGET_CONFIG=/emu/frida-gadget.config
exec "$@"
