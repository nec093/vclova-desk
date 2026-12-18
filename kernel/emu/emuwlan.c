/*
 * emuwlan - the module Android loads when Wi-Fi is switched on (built as wlan.ko)
 *
 * Android's libhardware_legacy insmod's /system/lib/modules/wlan.ko, looks for
 * "wlan" in /proc/modules and expects the interfaces wlan0 and p2p0 to exist
 * afterwards; switching Wi-Fi off removes the module again.  The emulator
 * bind-mounts this module over that path.  All it does is ask the built-in
 * simulator (emuhwsim.c) for the station radio and give it back on unload.
 *
 * This file is licensed under the GPL v2.
 */
#include <linux/module.h>
#include <linux/kernel.h>

int emuhwsim_sta_add(void);
void emuhwsim_sta_del(void);

/* libhardware_legacy writes the firmware path here when switching STA/AP */
static char *fwpath = "";
module_param(fwpath, charp, 0644);

static int __init emuwlan_init(void)
{
	return emuhwsim_sta_add();
}

static void __exit emuwlan_exit(void)
{
	emuhwsim_sta_del();
}

module_init(emuwlan_init);
module_exit(emuwlan_exit);

MODULE_DESCRIPTION("Clova Desk emulator virtual Wi-Fi (station radio)");
MODULE_LICENSE("GPL v2");
