/*
 * emuhwsim - virtual Wi-Fi for the Clova Desk emulator, on top of mac80211_hwsim
 *
 * This file is not compiled on its own: kernel/emu/apply.py appends it to the
 * emulator's copy of drivers/net/wireless/mac80211_hwsim.c (emuhwsim.c in the
 * kernel tree), because it needs the simulator's internals.  mac80211_hwsim
 * gives real 802.11 behaviour (scanning, authentication, association, WPA2
 * with software CCMP) between simulated radios.  Two radios are used:
 *
 *   access point  created at boot.  Its interface is called "emuap0" so that
 *                 Android does not take it for a Wi-Fi interface of its own.
 *                 /emu/ap_run.sh runs the stock wpa_supplicant on it in AP
 *                 mode (SSID / WPA2 passphrase of your choice).  Everything
 *                 the access point receives from its stations, except EAPOL,
 *                 is forwarded to an ordinary Ethernet device and back (module
 *                 parameter "lower", the virtio-net NIC that /emu_fixup.sh
 *                 renames to emuwl0): the "LAN side" of the access point.
 *                 While that NIC has no link the access point is out of
 *                 range (its radio is taken off the simulated medium).
 *
 *   station       "wlan0" and "p2p0", exactly what Android expects from the
 *                 real chip.  It appears when Android insmod's wlan.ko
 *                 (emuwlan.c) and disappears when Wi-Fi is switched off.
 *
 * This file is licensed under the GPL v2.
 */
#include <linux/compat.h>
#include <linux/if_arp.h>
#include <linux/workqueue.h>

static char *lower = "emuwl0";
module_param(lower, charp, 0444);
MODULE_PARM_DESC(lower, "Ethernet device behind the simulated access point");

/* Only read by /emu/ap_run.sh and /emu/wifi_seed.sh (through sysfs). */
static char *ap_ssid = "436c6f7661456d75";		/* "ClovaEmu" */
module_param(ap_ssid, charp, 0444);
MODULE_PARM_DESC(ap_ssid, "SSID of the access point, hex encoded");
static char *ap_psk = "";
module_param(ap_psk, charp, 0444);
MODULE_PARM_DESC(ap_psk, "WPA2 PSK of the access point (64 hex digits), empty = open network");

#define EMUHWSIM_AP_IFNAME	"emuap0"
static const u8 emuhwsim_bssid[ETH_ALEN] = { 0x02, 0x43, 0x4c, 0x4f, 0x56, 0x41 };

static DEFINE_MUTEX(emuhwsim_lock);			/* station radio add / del */
static struct mac80211_hwsim_data *emuhwsim_ap, *emuhwsim_sta;
static struct net_device __rcu *emuhwsim_ap_dev;
static struct net_device __rcu *emuhwsim_lower_dev;
static bool emuhwsim_in_range;

int emuhwsim_sta_add(void);
void emuhwsim_sta_del(void);
int emuhwsim_priv_ioctl(struct net_device *dev, struct ifreq *ifr, int cmd);

/* net/mac80211/iface.c; "local" is the private area of the wiphy */
struct ieee80211_local;
int ieee80211_if_add(struct ieee80211_local *local, const char *name,
		     struct wireless_dev **new_wdev, enum nl80211_iftype type,
		     struct vif_params *params);

static struct mac80211_hwsim_data *emuhwsim_radio(int idx)
{
	struct mac80211_hwsim_data *data, *found = NULL;

	spin_lock_bh(&hwsim_radio_lock);
	list_for_each_entry(data, &hwsim_radios, list) {
		if (data->idx == idx) {
			found = data;
			break;
		}
	}
	spin_unlock_bh(&hwsim_radio_lock);
	return found;
}

/* the interface mac80211 created together with the radio ("wlan%d"); RTNL held */
static struct net_device *emuhwsim_netdev(struct mac80211_hwsim_data *data)
{
	struct net_device *dev;

	for_each_netdev(&init_net, dev) {
		if (dev->ieee80211_ptr && dev->ieee80211_ptr->wiphy == data->hw->wiphy)
			return dev;
	}
	return NULL;
}

static int emuhwsim_set_mac(struct net_device *dev, const u8 *addr)
{
	struct sockaddr sa;

	sa.sa_family = ARPHRD_ETHER;
	memcpy(sa.sa_data, addr, ETH_ALEN);
	return dev_set_mac_address(dev, &sa);
}

/* ---- access point <-> Ethernet --------------------------------------------- */

static void emuhwsim_forward(struct sk_buff *skb, struct net_device *to)
{
	skb = skb_share_check(skb, GFP_ATOMIC);
	if (!skb)
		return;
	skb_push(skb, ETH_HLEN);		/* the Ethernet header is still in front */
	skb->dev = to;
	skb->pkt_type = PACKET_OUTGOING;
	dev_queue_xmit(skb);
}

/* frames the access point received from its stations */
static rx_handler_result_t emuhwsim_ap_rx(struct sk_buff **pskb)
{
	struct sk_buff *skb = *pskb;
	struct net_device *to;

	/* the WPA handshake is for the access point itself (wpa_supplicant) */
	if (skb->protocol == htons(ETH_P_PAE))
		return RX_HANDLER_PASS;
	to = rcu_dereference(emuhwsim_lower_dev);
	if (!to || !netif_running(to)) {
		kfree_skb(skb);
		return RX_HANDLER_CONSUMED;
	}
	emuhwsim_forward(skb, to);
	return RX_HANDLER_CONSUMED;
}

/* frames from the LAN side go out through the access point */
static rx_handler_result_t emuhwsim_lower_rx(struct sk_buff **pskb)
{
	struct sk_buff *skb = *pskb;
	struct net_device *to = rcu_dereference(emuhwsim_ap_dev);

	if (!to || !netif_running(to) || !netif_carrier_ok(to)) {
		kfree_skb(skb);
		return RX_HANDLER_CONSUMED;
	}
	emuhwsim_forward(skb, to);
	return RX_HANDLER_CONSUMED;
}

/* no link on the LAN side = the access point is out of range; RTNL held */
static void emuhwsim_update_range(void)
{
	struct net_device *ldev = rtnl_dereference(emuhwsim_lower_dev);
	bool in_range = ldev && netif_running(ldev) && netif_carrier_ok(ldev);

	if (!emuhwsim_ap || in_range == emuhwsim_in_range)
		return;
	emuhwsim_in_range = in_range;
	emuhwsim_ap->group = in_range ? 1 : 0;	/* radios only hear their own group */
	pr_info("emuwifi: access point %s\n", in_range ? "in range" : "out of range");
}

static void emuhwsim_open_lower(struct work_struct *work)
{
	struct net_device *ldev;

	rtnl_lock();
	ldev = rtnl_dereference(emuhwsim_lower_dev);
	if (ldev) {
		dev_open(ldev);
		emuhwsim_update_range();
	}
	rtnl_unlock();
}
static DECLARE_WORK(emuhwsim_open_work, emuhwsim_open_lower);

static int emuhwsim_netdev_event(struct notifier_block *nb, unsigned long event, void *ptr)
{
	struct net_device *dev = netdev_notifier_info_to_dev(ptr);
	struct net_device *ldev = rtnl_dereference(emuhwsim_lower_dev);

	switch (event) {
	case NETDEV_REGISTER:
	case NETDEV_CHANGENAME:
		if (ldev || strcmp(dev->name, lower) || dev->ieee80211_ptr)
			break;
		if (netdev_rx_handler_register(dev, emuhwsim_lower_rx, NULL)) {
			pr_err("emuwifi: cannot attach to %s\n", dev->name);
			break;
		}
		dev_hold(dev);
		/* the stations have MAC addresses of their own */
		dev_set_promiscuity(dev, 1);
		rcu_assign_pointer(emuhwsim_lower_dev, dev);
		pr_info("emuwifi: access point \"%s\" bridged to %s (%pM)\n",
			EMUHWSIM_AP_IFNAME, dev->name, dev->dev_addr);
		schedule_work(&emuhwsim_open_work);
		break;
	case NETDEV_UNREGISTER:
		if (dev != ldev)
			break;
		RCU_INIT_POINTER(emuhwsim_lower_dev, NULL);
		netdev_rx_handler_unregister(dev);
		dev_set_promiscuity(dev, -1);
		dev_put(dev);
		emuhwsim_update_range();
		break;
	case NETDEV_UP:
	case NETDEV_DOWN:
	case NETDEV_CHANGE:
		if (dev == ldev)
			emuhwsim_update_range();
		break;
	}
	return NOTIFY_DONE;
}

static struct notifier_block emuhwsim_netdev_nb = {
	.notifier_call = emuhwsim_netdev_event,
};

/* ---- station radio (wlan.ko) ------------------------------------------------- */

int emuhwsim_sta_add(void)
{
	struct mac80211_hwsim_data *data;
	struct net_device *dev, *ldev, *p2p;
	u8 mac[ETH_ALEN];
	int idx, err = 0;

	mutex_lock(&emuhwsim_lock);
	if (emuhwsim_sta) {
		err = -EBUSY;
		goto out;
	}
	idx = mac80211_hwsim_create_radio(1, NULL, NULL, false, false, false);
	if (idx < 0) {
		err = idx;
		goto out;
	}
	data = emuhwsim_radio(idx);
	if (!data) {
		err = -ENODEV;
		goto out;
	}

	rtnl_lock();
	dev = emuhwsim_netdev(data);
	if (!dev) {
		err = -ENODEV;
	} else {
		/* Android's MAC address stays the one of the NIC, as before */
		ldev = rtnl_dereference(emuhwsim_lower_dev);
		if (ldev) {
			memcpy(mac, ldev->dev_addr, ETH_ALEN);
			emuhwsim_set_mac(dev, mac);
		} else {
			memcpy(mac, dev->dev_addr, ETH_ALEN);
		}
		if (strcmp(dev->name, "wlan0"))
			err = dev_change_name(dev, "wlan0");
	}
	if (!err) {
		/* the stock init script starts wpa_supplicant on wlan0 and p2p0 */
		err = ieee80211_if_add(wiphy_priv(data->hw->wiphy), "p2p0", NULL,
				       NL80211_IFTYPE_STATION, NULL);
		p2p = err ? NULL : __dev_get_by_name(&init_net, "p2p0");
		if (p2p) {
			mac[0] |= 0x02;		/* locally administered variant */
			mac[4] ^= 0x80;
			emuhwsim_set_mac(p2p, mac);
		}
	}
	rtnl_unlock();

	if (err) {
		spin_lock_bh(&hwsim_radio_lock);
		list_del(&data->list);
		spin_unlock_bh(&hwsim_radio_lock);
		mac80211_hwsim_destroy_radio(data);
		pr_err("emuwifi: cannot set up wlan0 / p2p0: %d\n", err);
		goto out;
	}
	emuhwsim_sta = data;
	pr_info("emuwifi: station radio added (wlan0, p2p0)\n");
out:
	mutex_unlock(&emuhwsim_lock);
	return err;
}
EXPORT_SYMBOL_GPL(emuhwsim_sta_add);

void emuhwsim_sta_del(void)
{
	struct mac80211_hwsim_data *data;

	mutex_lock(&emuhwsim_lock);
	data = emuhwsim_sta;
	emuhwsim_sta = NULL;
	if (data) {
		spin_lock_bh(&hwsim_radio_lock);
		list_del(&data->list);
		spin_unlock_bh(&hwsim_radio_lock);
		mac80211_hwsim_destroy_radio(data);
		pr_info("emuwifi: station radio removed\n");
	}
	mutex_unlock(&emuhwsim_lock);
}
EXPORT_SYMBOL_GPL(emuhwsim_sta_del);

/* ---- "DRIVER <command>" from wpa_supplicant ------------------------------------ */
/*
 * Android's wpa_supplicant sends private commands (MACADDR, COUNTRY,
 * SETSUSPENDMODE, BTCOEXMODE ...) with SIOCDEVPRIVATE+1, which mac80211
 * interfaces do not implement.  Only MACADDR has a meaningful answer here;
 * everything else is acknowledged.  Hooked into mac80211's net_device_ops by
 * apply.py.
 */
struct emuhwsim_priv_cmd {
	char __user *buf;
	int used_len;
	int total_len;
};

#ifdef CONFIG_COMPAT
struct emuhwsim_priv_cmd32 {
	compat_uptr_t buf;
	int used_len;
	int total_len;
};
#endif

int emuhwsim_priv_ioctl(struct net_device *dev, struct ifreq *ifr, int cmd)
{
	struct emuhwsim_priv_cmd pc;
	char command[64];
	char reply[64];
	int n;

	if (cmd != SIOCDEVPRIVATE + 1)
		return -EOPNOTSUPP;

#ifdef CONFIG_COMPAT
	if (is_compat_task()) {
		struct emuhwsim_priv_cmd32 pc32;

		if (copy_from_user(&pc32, ifr->ifr_data, sizeof(pc32)))
			return -EFAULT;
		pc.buf = compat_ptr(pc32.buf);
		pc.used_len = pc32.used_len;
		pc.total_len = pc32.total_len;
	} else
#endif
	if (copy_from_user(&pc, ifr->ifr_data, sizeof(pc)))
		return -EFAULT;

	if (pc.total_len <= 0)
		return -EINVAL;
	n = min_t(int, pc.total_len, sizeof(command) - 1);
	if (copy_from_user(command, pc.buf, n))
		return -EFAULT;
	command[n] = '\0';

	if (!strncasecmp(command, "MACADDR", 7))
		n = scnprintf(reply, sizeof(reply), "Macaddr = %pM", dev->dev_addr);
	else
		n = scnprintf(reply, sizeof(reply), "OK");
	if (n + 1 > pc.total_len)
		return -ENOSPC;
	if (copy_to_user(pc.buf, reply, n + 1))
		return -EFAULT;
	return 0;
}

/* ---- boot ---------------------------------------------------------------------- */

static int __init emuhwsim_init(void)
{
	struct net_device *dev;
	int idx, err;

	if (IS_ERR_OR_NULL(hwsim_class))
		return -ENODEV;		/* mac80211_hwsim itself did not come up */

	idx = mac80211_hwsim_create_radio(1, NULL, NULL, false, false, false);
	if (idx < 0) {
		pr_err("emuwifi: cannot create the access point radio: %d\n", idx);
		return idx;
	}
	emuhwsim_ap = emuhwsim_radio(idx);
	if (!emuhwsim_ap)
		return -ENODEV;
	emuhwsim_ap->group = 0;		/* out of range until the LAN side is up */

	rtnl_lock();
	dev = emuhwsim_netdev(emuhwsim_ap);
	err = dev ? 0 : -ENODEV;
	if (!err)
		err = emuhwsim_set_mac(dev, emuhwsim_bssid);
	if (!err)
		err = dev_change_name(dev, EMUHWSIM_AP_IFNAME);
	if (!err)
		err = netdev_rx_handler_register(dev, emuhwsim_ap_rx, NULL);
	if (!err) {
		dev_hold(dev);
		rcu_assign_pointer(emuhwsim_ap_dev, dev);
	}
	rtnl_unlock();
	if (err) {
		pr_err("emuwifi: cannot set up %s: %d\n", EMUHWSIM_AP_IFNAME, err);
		return err;
	}

	/* also replays NETDEV_REGISTER for the devices that already exist */
	register_netdevice_notifier(&emuhwsim_netdev_nb);
	pr_info("emuwifi: access point radio %s (%pM) ready, waiting for %s\n",
		EMUHWSIM_AP_IFNAME, emuhwsim_bssid, lower);
	return 0;
}
late_initcall(emuhwsim_init);
