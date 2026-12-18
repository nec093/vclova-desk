#!/usr/bin/env python3
"""Clova Desk カーネルソース (msm-3.18) にエミュレータ用の変更を入れる。何度実行しても同じ結果になる。

usage: apply.py <kernel source dir> <this emu dir>

1. emufb  : QEMU ramfb 用フレームバッファドライバ (drivers/video/fbdev/emufb.c)
2. selinux: "emu_selinux_permissive" ブートパラメータ。指定時は setenforce(1) を無視する。
            user ビルドの init は必ず enforcing にしようとするが、実機用ポリシーは
            エミュレータ用に追加したデバイス/サービスを許可していないため。
3. virtio_input: 4.1 以降のドライバを 3.18 向けに移植 (あれば)
4. emusnd : ハードウェア無しの ALSA カード (sound/drivers/emusnd.c)
5. 仮想 Wi-Fi: mac80211_hwsim ベース (emuhwsim.c, emuwlan.c -> wlan.ko)
6. emubt  : 仮想 Bluetooth (/dev/smd3, /dev/smd2。外部コントローラへの HCI ブリッジ + 内蔵コントローラ)
"""
import os
import re
import shutil
import sys

K, EMU = sys.argv[1], sys.argv[2]


def patch(path, marker, fn):
    p = os.path.join(K, path)
    s = open(p, encoding="utf-8", errors="surrogateescape").read()
    if marker in s:
        print(f"  = {path} (already patched)")
        return
    new = fn(s)
    if new == s:
        sys.exit(f"patch failed: anchor not found in {path}")
    open(p, "w", encoding="utf-8", errors="surrogateescape").write(new)
    print(f"  * {path}")


def copy(name, dst):
    shutil.copyfile(os.path.join(EMU, name), os.path.join(K, dst))
    print(f"  + {dst}")


def replace_once(s, old, new):
    if old not in s:
        return s
    return s.replace(old, new, 1)


# ---- 1. emufb
copy("emufb.c", "drivers/video/fbdev/emufb.c")
patch("drivers/video/fbdev/Kconfig", "config FB_EMU", lambda s: replace_once(
    s, "config FB_SIMPLE\n", """config FB_EMU
	bool "Clova Desk emulator framebuffer (QEMU ramfb)"
	depends on (FB = y) && OF
	select FB_CFB_FILLRECT
	select FB_CFB_COPYAREA
	select FB_CFB_IMAGEBLIT
	help
	  RAM framebuffer that is handed to QEMU's ramfb device via fw_cfg.

config FB_SIMPLE
"""))
patch("drivers/video/fbdev/Makefile", "CONFIG_FB_EMU", lambda s: replace_once(
    s, "obj-$(CONFIG_FB_SIMPLE)", "obj-$(CONFIG_FB_EMU)              += emufb.o\nobj-$(CONFIG_FB_SIMPLE)"))

# ---- 2. selinux permissive override
SEL_SETUP = """
/* Clova Desk emulator: "emu_selinux_permissive" keeps SELinux permissive. */
static int selinux_emu_permissive;
static int __init selinux_emu_permissive_setup(char *str)
{
	selinux_emu_permissive = 1;
	return 1;
}
__setup("emu_selinux_permissive", selinux_emu_permissive_setup);

#ifdef CONFIG_SECURITY_SELINUX_DEVELOP
static ssize_t sel_write_enforce("""


def sel(s):
    s = replace_once(s, "\n#ifdef CONFIG_SECURITY_SELINUX_DEVELOP\nstatic ssize_t sel_write_enforce(", SEL_SETUP)
    s = replace_once(s, """	if (sscanf(page, "%d", &new_value) != 1)
		goto out;

	if (new_value != selinux_enforcing) {""", """	if (sscanf(page, "%d", &new_value) != 1)
		goto out;

	if (selinux_emu_permissive)
		new_value = 0;

	if (new_value != selinux_enforcing) {""")
    return s


patch("security/selinux/selinuxfs.c", "selinux_emu_permissive", sel)

# ---- 3. virtio_input backport
if os.path.exists(os.path.join(EMU, "virtio_input.c")):
    copy("virtio_input.c", "drivers/virtio/virtio_input.c")
    copy("virtio_input.h", "include/uapi/linux/virtio_input.h")
    patch("drivers/virtio/Kconfig", "config VIRTIO_INPUT", lambda s: replace_once(
        s, "config VIRTIO_MMIO\n", """config VIRTIO_INPUT
	tristate "Virtio input driver"
	depends on VIRTIO
	depends on INPUT
	---help---
	 This driver supports virtio input devices such as
	 keyboards, mice and tablets.

config VIRTIO_MMIO
"""))
    patch("drivers/virtio/Makefile", "CONFIG_VIRTIO_INPUT", lambda s: s.rstrip("\n") +
          "\nobj-$(CONFIG_VIRTIO_INPUT) += virtio_input.o\n")
    patch("include/uapi/linux/virtio_ids.h", "VIRTIO_ID_INPUT", lambda s: replace_once(
        s, "#endif /* _LINUX_VIRTIO_IDS_H */",
        "#define VIRTIO_ID_INPUT        18 /* virtio input */\n\n#endif /* _LINUX_VIRTIO_IDS_H */"))
    patch("include/uapi/linux/Kbuild", "virtio_input.h", lambda s: replace_once(
        s, "header-y += virtio_ids.h\n", "header-y += virtio_ids.h\nheader-y += virtio_input.h\n"))

# ---- 3b. PL011: DMA 無し構成 (pl011_dma_flush_buffer が NULL マクロ) でビルドできない CAF 側のバグ
patch("drivers/tty/serial/amba-pl011.c", "port->ops->flush_buffer(port)", lambda s: replace_once(
    s, "\tpl011_dma_flush_buffer(port);\n}\n",
    "\tif (port->ops->flush_buffer)\n\t\tport->ops->flush_buffer(port);\n}\n"))

# ---- 3c. virtio_blk: 1 ディスクあたり 15 -> 63 パーティション (実機 eMMC は 55 パーティション)
patch("drivers/block/virtio_blk.c", "#define PART_BITS 6", lambda s: replace_once(
    s, "#define PART_BITS 4\n", "#define PART_BITS 6\n"))

# ---- 3d. emusnd: ALSA カード (再生/録音 PCM <-> /dev/emusnd_out, /dev/emusnd_in)
copy("emusnd.c", "sound/drivers/emusnd.c")
patch("sound/drivers/Kconfig", "config SND_EMUSND", lambda s: replace_once(
    s, "config SND_DUMMY\n", """config SND_EMUSND
	tristate "Clova Desk emulator sound card (PCM to character device pipe)"
	select SND_PCM
	help
	  Sound card without hardware: playback data can be read from
	  /dev/emusnd_out and capture data is taken from /dev/emusnd_in.

config SND_DUMMY
"""))
patch("sound/drivers/Makefile", "CONFIG_SND_EMUSND", lambda s: s.rstrip("\n") + "\nobj-$(CONFIG_SND_EMUSND) += emusnd.o\n")

# ---- 3e. 仮想 Wi-Fi: mac80211_hwsim の上に載せる (emuhwsim.c) + Android が読み込む wlan.ko (emuwlan.c)
# 以前の版 (cfg80211 だけの簡易ドライバ emuwifi.c) の痕跡を取り除く
_p = os.path.join(K, "drivers/net/wireless/emuwifi.c")
if os.path.exists(_p):
    os.remove(_p)
    print("  - drivers/net/wireless/emuwifi.c")
for _path, _pat in (("drivers/net/wireless/Kconfig", r"\nconfig EMU_WIFI\n(?:\t.*\n|\n)+?(?=endif # WLAN)"),
                    ("drivers/net/wireless/Makefile", r"\n\nobj-\$\(CONFIG_EMU_WIFI\) \+= wlan\.o\nwlan-y := emuwifi\.o\n")):
    _f = os.path.join(K, _path)
    _s = open(_f, encoding="utf-8", errors="surrogateescape").read()
    _n = re.sub(_pat, "\n", _s)
    if _n != _s:
        open(_f, "w", encoding="utf-8", errors="surrogateescape").write(_n)
        print(f"  - {_path} (EMU_WIFI)")

# emuhwsim.c = このツリーの mac80211_hwsim.c (起動時に無線機を作らないようにしたもの) + kernel/emu/emuhwsim.c。
# シミュレータ内部の static 関数を使うため、1 つの翻訳単位にまとめる。
copy("emuhwsim.c", "drivers/net/wireless/emuhwsim_glue.c")
_s = open(os.path.join(K, "drivers/net/wireless/mac80211_hwsim.c"), encoding="utf-8", errors="surrogateescape").read()
_old = "static int radios = 2;\n"
if _old not in _s:
    sys.exit("patch failed: 'static int radios = 2;' not found in mac80211_hwsim.c")
_s = _s.replace(_old, "static int radios;	/* Clova Desk emulator: the radios are created by emuhwsim_glue.c */\n", 1)
# Android は「スキャン結果の時刻 (BSS の TSF) = 起動からの経過時間」を前提に、スキャン開始より古い結果を
# キャッシュとして捨てる。シミュレータの TSF は実時刻で、しかもプローブ応答には入らない (0 のまま) ので、
# TSF を起動からの時間にし、プローブ応答にも入れる。
for _old, _new in (
    ("\treturn ktime_to_us(ktime_get_real());\n",
     "\treturn ktime_to_us(ktime_get_boottime());\t/* Clova Desk emulator: Android expects time since boot */\n"),
    ("""	if (ieee80211_is_beacon(hdr->frame_control) ||
	    ieee80211_is_probe_resp(hdr->frame_control))
		now = data->abs_bcn_ts;
	else
		now = mac80211_hwsim_get_tsf_raw();
""", """	if (ieee80211_is_probe_resp(hdr->frame_control)) {
		/* Clova Desk emulator: probe responses carry a timestamp, too */
		struct ieee80211_mgmt *emu_mgmt = (struct ieee80211_mgmt *)skb->data;

		now = mac80211_hwsim_get_tsf_raw();
		if (skb->len >= offsetof(struct ieee80211_mgmt, u.probe_resp.variable))
			emu_mgmt->u.probe_resp.timestamp = cpu_to_le64(now + data->tsf_offset);
	} else if (ieee80211_is_beacon(hdr->frame_control))
		now = data->abs_bcn_ts;
	else
		now = mac80211_hwsim_get_tsf_raw();
"""),
):
    if _old not in _s:
        sys.exit("patch failed: TSF anchor not found in mac80211_hwsim.c")
    _s = _s.replace(_old, _new, 1)
_s = ("/* Generated by kernel/emu/apply.py from mac80211_hwsim.c - do not edit. */\n" + _s +
      '\n#include "emuhwsim_glue.c"\n')
_p = os.path.join(K, "drivers/net/wireless/emuhwsim.c")
if not os.path.exists(_p) or open(_p, encoding="utf-8", errors="surrogateescape").read() != _s:
    open(_p, "w", encoding="utf-8", errors="surrogateescape").write(_s)
    print("  + drivers/net/wireless/emuhwsim.c (generated)")
copy("emuwlan.c", "drivers/net/wireless/emuwlan.c")
patch("drivers/net/wireless/Kconfig", "config EMU_HWSIM", lambda s: replace_once(
    s, "\nendif # WLAN", """
config EMU_HWSIM
	bool "Clova Desk emulator virtual Wi-Fi (mac80211_hwsim based)"
	depends on MAC80211=y
	help
	  Simulated access point radio (emuap0, bridged to an Ethernet
	  device) and an on-demand station radio (wlan0, p2p0).

config EMU_WLAN
	tristate "Clova Desk emulator station radio loader (module wlan.ko)"
	depends on EMU_HWSIM
	help
	  The module Android insmod's when Wi-Fi is switched on.

endif # WLAN"""))
patch("drivers/net/wireless/Makefile", "CONFIG_EMU_HWSIM", lambda s: s.rstrip("\n") +
      "\n\nobj-$(CONFIG_EMU_HWSIM) += emuhwsim.o\nobj-$(CONFIG_EMU_WLAN) += wlan.o\nwlan-y := emuwlan.o\n")


# mac80211 のインターフェースに Android の "DRIVER ..." 用 ioctl を付ける (実装は emuhwsim.c)
def mac80211_ioctl(s):
    s = replace_once(s, "static const struct net_device_ops ieee80211_dataif_ops = {\n", """#ifdef CONFIG_EMU_HWSIM
int emuhwsim_priv_ioctl(struct net_device *dev, struct ifreq *ifr, int cmd);
#endif

static const struct net_device_ops ieee80211_dataif_ops = {
#ifdef CONFIG_EMU_HWSIM
	.ndo_do_ioctl		= emuhwsim_priv_ioctl,
#endif
""")
    return s


patch("net/mac80211/iface.c", "emuhwsim_priv_ioctl", mac80211_ioctl)

# ---- 3f. emubt: 仮想 Bluetooth コントローラ (/dev/smd3, /dev/smd2)
copy("emubt.c", "drivers/misc/emubt.c")


def misc_kconfig(s):
    head, sep, tail = s.rpartition("endmenu")
    return head + """config EMU_BT
	bool "Clova Desk emulator virtual Bluetooth controller"
	depends on INET
	select CRYPTO
	select CRYPTO_AES
	help
	  Provides /dev/smd3 and /dev/smd2 (the HCI channels of the Qualcomm
	  Bluetooth chip).  HCI is passed to an external virtual controller
	  over TCP, or answered by a built-in controller without any radio.

""" + sep + tail


patch("drivers/misc/Kconfig", "config EMU_BT", misc_kconfig)
patch("drivers/misc/Makefile", "CONFIG_EMU_BT", lambda s: s.rstrip("\n") +
      "\nobj-$(CONFIG_EMU_BT) += emubt.o\n")

# 以前の版が入れていた emuusb (/sys/class/android_usb のプレースホルダ) は廃止。ソースツリーに
# 残っていれば取り除く。
_p = os.path.join(K, "drivers/misc/emuusb.c")
if os.path.exists(_p):
    os.remove(_p)
    print("  - drivers/misc/emuusb.c")
for _path, _pat in (("drivers/misc/Kconfig", r"config EMU_USB\n(?:\t.*\n)+\n"),
                    ("drivers/misc/Makefile", r"obj-\$\(CONFIG_EMU_USB\) \+= emuusb\.o\n")):
    _f = os.path.join(K, _path)
    _s = open(_f, encoding="utf-8", errors="surrogateescape").read()
    _n = re.sub(_pat, "", _s)
    if _n != _s:
        open(_f, "w", encoding="utf-8", errors="surrogateescape").write(_n)
        print(f"  - {_path} (EMU_USB)")

# ---- 4. リポジトリで欠落しているヘッダの補完
# clovadevice/desk は大文字小文字を区別しない環境から登録されたらしく、上流 3.18 にある
# xt_connmark.h / xt_CONNMARK.h のような同名ペアの片方が入っていない。
# 定義だけの小さな uapi ヘッダはここで補う (内容は上流 Linux 3.18 と同じ定義)。
# 本体 .c が欠けている機能 (xt_TCPMSS.c, xt_hl.c, xt_DSCP.c, xt_RATEEST.c) は emu.config で無効化。
RESTORE = {
    "include/uapi/linux/netfilter/xt_connmark.h": """#ifndef _XT_CONNMARK_H
#define _XT_CONNMARK_H

#include <linux/types.h>

/* Copyright (C) 2002,2004 MARA Systems AB <http://www.marasystems.com>
 * by Henrik Nordstrom <hno@marasystems.com>
 *
 * This program is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2 of the License, or
 * (at your option) any later version.
 */

enum {
	XT_CONNMARK_SET = 0,
	XT_CONNMARK_SAVE,
	XT_CONNMARK_RESTORE
};

struct xt_connmark_tginfo1 {
	__u32 ctmark, ctmask, nfmask;
	__u8 mode;
};

struct xt_connmark_mtinfo1 {
	__u32 mark, mask;
	__u8 invert;
};

#endif /*_XT_CONNMARK_H*/
""",
    "include/uapi/linux/netfilter/xt_dscp.h": """/* x_tables module for matching the IPv4/IPv6 DSCP field
 *
 * (C) 2002 Harald Welte <laforge@gnumonks.org>
 * This software is distributed under GNU GPL v2, 1991
 *
 * See RFC2474 for a description of the DSCP field within the IP Header.
 */
#ifndef _XT_DSCP_H
#define _XT_DSCP_H

#include <linux/types.h>

#define XT_DSCP_MASK	0xfc	/* 11111100 */
#define XT_DSCP_SHIFT	2
#define XT_DSCP_MAX	0x3f	/* 00111111 */

/* match info */
struct xt_dscp_info {
	__u8 dscp;
	__u8 invert;
};

struct xt_tos_match_info {
	__u8 tos_mask;
	__u8 tos_value;
	__u8 invert;
};

#endif /* _XT_DSCP_H */
""",
    "include/uapi/linux/netfilter/xt_MARK.h": """#ifndef _XT_MARK_H_target
#define _XT_MARK_H_target

#include <linux/netfilter/xt_mark.h>

#endif /*_XT_MARK_H_target */
""",
    "include/uapi/linux/netfilter/xt_TCPMSS.h": """#ifndef _XT_TCPMSS_H
#define _XT_TCPMSS_H

#include <linux/types.h>

struct xt_tcpmss_info {
	__u16 mss;
};

#define XT_TCPMSS_CLAMP_PMTU 0xffff

#endif /* _XT_TCPMSS_H */
""",
}
for rel, text in RESTORE.items():
    p = os.path.join(K, rel)
    if os.path.exists(p):
        print(f"  = {rel} (present)")
    else:
        open(p, "w").write(text)
        print(f"  + {rel} (restored)")

print("apply: done")
