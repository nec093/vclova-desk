/*
 * emubt - virtual Bluetooth controller for the Clova Desk emulator
 *
 * On the real device the Bluetooth host stack (bluedroid + Qualcomm's
 * libbt-vendor) talks HCI to the WCN36xx chip through two SMD channels:
 *
 *   /dev/smd3   HCI commands (host -> controller) and events (controller -> host)
 *   /dev/smd2   ACL data
 *
 * Both carry raw HCI packets without the H4 packet type byte.  This driver
 * provides the two device nodes and one of two controllers behind them:
 *
 *   external  When the module parameter "host" names a TCP endpoint
 *             (emubt.host=10.0.2.2:6402, i.e. port 6402 of the PC through
 *             QEMU's user network), a kernel thread keeps a connection to it
 *             and the HCI traffic is passed through in H4 framing.  The
 *             endpoint is a virtual controller such as netsimd / RootCanal,
 *             which also carries the "radio" to other virtual devices
 *             (Bluetooth LE and Classic).
 *   built-in  Without a connection the driver answers the commands itself,
 *             like a controller that never finds or connects to anything:
 *             Bluetooth can be switched on, the adapter has an address and a
 *             name, scanning and advertising "work", but no other device is
 *             ever in range.
 *
 * Which one is used is decided whenever the host stack sends HCI Reset (the
 * first command after power-on).  If the connection is lost while it is in
 * use, the stack gets a Hardware Error event and the built-in controller
 * takes over.
 *
 * This file is licensed under the GPL v2.
 */
#define pr_fmt(fmt) "emubt: " fmt

#include <linux/module.h>
#include <linux/kernel.h>
#include <linux/crypto.h>
#include <linux/err.h>
#include <linux/delay.h>
#include <linux/fs.h>
#include <linux/in.h>
#include <linux/inet.h>
#include <linux/kfifo.h>
#include <linux/kthread.h>
#include <linux/miscdevice.h>
#include <linux/mutex.h>
#include <linux/net.h>
#include <linux/poll.h>
#include <linux/random.h>
#include <linux/sched.h>
#include <linux/slab.h>
#include <linux/tcp.h>
#include <linux/termios.h>
#include <linux/uaccess.h>
#include <linux/wait.h>
#include <net/sock.h>
#include <asm/unaligned.h>

/* BD_ADDR as usually written, e.g. emubt.bdaddr=00:1f:31:00:00:ae */
static char *bdaddr = "00:1f:31:00:00:ae";
module_param(bdaddr, charp, 0444);
MODULE_PARM_DESC(bdaddr, "Bluetooth device address of the built-in controller");

/* e.g. emubt.host=10.0.2.2:6402 (netsimd / RootCanal on the PC) */
static char *host = "";
module_param(host, charp, 0444);
MODULE_PARM_DESC(host, "external controller, HCI H4 over TCP (a.b.c.d:port); empty = built-in only");

/* status for user space: /sys/module/emubt/parameters/{connected,external} */
static bool connected;
module_param(connected, bool, 0444);
MODULE_PARM_DESC(connected, "the connection to the external controller is up");
static bool external;
module_param(external, bool, 0444);
MODULE_PARM_DESC(external, "the Bluetooth stack is currently using the external controller");

static bool debug;
module_param(debug, bool, 0644);
MODULE_PARM_DESC(debug, "log every HCI command");

#define EMUBT_FIFO_SIZE		65536
#define EMUBT_NAME_LEN		248
#define EMUBT_ACL_MAX		4096	/* largest ACL payload accepted from the stack */

#define H4_COMMAND		0x01
#define H4_ACL			0x02
#define H4_SCO			0x03
#define H4_EVENT		0x04
#define H4_ISO			0x05

#define OP_RESET		0x0c03
#define OP_SET_EVENT_FILTER	0x0c05
#define OP_LE_SET_ADV_PARAMS	0x2006

#define EVT_INQUIRY_COMPLETE	0x01
#define EVT_CONN_COMPLETE	0x03
#define EVT_REMOTE_NAME		0x07
#define EVT_CMD_COMPLETE	0x0e
#define EVT_CMD_STATUS		0x0f
#define EVT_HARDWARE_ERROR	0x10
#define EVT_LE_META		0x3e

#define ERR_UNKNOWN_COMMAND	0x01
#define ERR_NO_CONNECTION	0x02
#define ERR_PAGE_TIMEOUT	0x04
#define ERR_CMD_DISALLOWED	0x0c

struct emubt_file {
	bool is_cmd;			/* smd3 (commands/events) or smd2 (ACL) */
	struct mutex lock;
	struct kfifo events;		/* what read() returns: events or ACL packets */
	wait_queue_head_t wq;
	u8 *pkt;			/* command / ACL packet being assembled */
	size_t pkt_len;
	size_t skip;			/* oversized ACL packet: bytes still to drop */
};

/*
 * The sessions that currently own the chip (the most recent open of each
 * node), and the connection to the external controller.
 *
 * Lock order: emubt_sess_lock -> emubt_file.lock -> emubt_tx_lock.
 */
static DEFINE_MUTEX(emubt_sess_lock);
static struct emubt_file *emubt_cmd_sess, *emubt_acl_sess;
static bool emubt_drop_until_reset;	/* discard what the controller sent before our Reset */

static DEFINE_MUTEX(emubt_tx_lock);
static struct socket *emubt_sock;
static struct task_struct *emubt_task;
static __be32 emubt_host_addr;
static u16 emubt_host_port;

/* controller state shared by all sessions */
static DEFINE_MUTEX(emubt_state_lock);
static u8 emubt_addr[6];		/* little endian, as on the wire */
static u8 emubt_name[EMUBT_NAME_LEN];
static u8 emubt_cod[3];
static u8 emubt_scan_enable;
static bool emubt_ssp_host, emubt_le_host, emubt_le_simul_host;
static bool emubt_le_connecting;

/* LMP features of a typical Bluetooth 4.0 dual mode controller */
static const u8 emubt_features[8] = { 0xff, 0xff, 0x8f, 0xfe, 0xdb, 0xff, 0x5b, 0x87 };

static void emubt_reset_state(void)
{
	memset(emubt_name, 0, sizeof(emubt_name));
	strlcpy(emubt_name, "Clova Desk (emulator)", sizeof(emubt_name));
	memset(emubt_cod, 0, sizeof(emubt_cod));
	emubt_scan_enable = 0;
	emubt_ssp_host = emubt_le_host = emubt_le_simul_host = false;
	emubt_le_connecting = false;
}

/* ---- events -------------------------------------------------------------- */

static void emubt_event(struct emubt_file *f, u8 code, const u8 *params, size_t len)
{
	u8 hdr[2] = { code, len };

	if (kfifo_avail(&f->events) < sizeof(hdr) + len) {
		pr_warn("event queue full, event 0x%02x dropped\n", code);
		return;
	}
	kfifo_in(&f->events, hdr, sizeof(hdr));
	kfifo_in(&f->events, params, len);
}

/* Command Complete: status followed by the return parameters */
static void emubt_complete(struct emubt_file *f, u16 opcode, u8 status,
			   const u8 *ret, size_t ret_len)
{
	u8 p[255];

	if (ret_len > sizeof(p) - 4)
		ret_len = sizeof(p) - 4;
	p[0] = 1;			/* the host may send one more command */
	p[1] = opcode & 0xff;
	p[2] = opcode >> 8;
	p[3] = status;
	if (ret_len)
		memcpy(p + 4, ret, ret_len);
	emubt_event(f, EVT_CMD_COMPLETE, p, 4 + ret_len);
}

static void emubt_status(struct emubt_file *f, u16 opcode, u8 status)
{
	u8 p[4] = { status, 1, opcode & 0xff, opcode >> 8 };

	emubt_event(f, EVT_CMD_STATUS, p, sizeof(p));
}

/* HCI LE Encrypt: AES-128 with key and data in little endian byte order */
static void emubt_le_encrypt(const u8 *key, const u8 *plain, u8 *out)
{
	struct crypto_cipher *tfm;
	u8 k[16], in[16], enc[16];
	int i;

	memset(out, 0, 16);
	tfm = crypto_alloc_cipher("aes", 0, 0);
	if (IS_ERR(tfm))
		return;
	for (i = 0; i < 16; i++) {
		k[i] = key[15 - i];
		in[i] = plain[15 - i];
	}
	if (!crypto_cipher_setkey(tfm, k, 16)) {
		crypto_cipher_encrypt_one(tfm, enc, in);
		for (i = 0; i < 16; i++)
			out[i] = enc[15 - i];
	}
	crypto_free_cipher(tfm);
}

/* ---- external controller (HCI H4 over TCP) -------------------------------- */

/* send one packet; f->lock of the calling session may be held */
static int emubt_send(u8 type, const u8 *pkt, size_t len)
{
	struct kvec vec[2] = {
		{ .iov_base = &type, .iov_len = 1 },
		{ .iov_base = (void *)pkt, .iov_len = len },
	};
	struct msghdr msg = { .msg_flags = MSG_NOSIGNAL };
	int ret = -ENOTCONN;

	mutex_lock(&emubt_tx_lock);
	if (emubt_sock) {
		ret = kernel_sendmsg(emubt_sock, &msg, vec, 2, 1 + len);
		if (ret == 1 + len) {
			ret = 0;
		} else {
			if (ret >= 0)
				ret = -EIO;
			/* wake the receiver; it tears the connection down */
			kernel_sock_shutdown(emubt_sock, SHUT_RDWR);
		}
	}
	mutex_unlock(&emubt_tx_lock);
	return ret;
}

static int emubt_recv(struct socket *sock, u8 *buf, size_t len)
{
	size_t done = 0;

	while (done < len) {
		struct kvec vec = { .iov_base = buf + done, .iov_len = len - done };
		struct msghdr msg = { .msg_flags = MSG_NOSIGNAL };
		int n = kernel_recvmsg(sock, &msg, &vec, 1, len - done, 0);

		if (n <= 0)
			return n ? n : -ECONNRESET;
		done += n;
	}
	return 0;
}

/* an event or ACL packet from the external controller, without the type byte */
static void emubt_deliver(bool is_event, const u8 *pkt, size_t len)
{
	struct emubt_file *f;
	int tries = 400;		/* up to 2 s for a slow reader */

	mutex_lock(&emubt_sess_lock);
	f = is_event ? emubt_cmd_sess : emubt_acl_sess;
	if (!f || !external || !emubt_cmd_sess)
		goto out;
	if (emubt_drop_until_reset) {
		/* stale until the Command Complete of the stack's own Reset */
		if (!is_event || len < 6 || pkt[0] != EVT_CMD_COMPLETE ||
		    get_unaligned_le16(pkt + 3) != OP_RESET)
			goto out;
		emubt_drop_until_reset = false;
	}
	if (debug && is_event)
		pr_info("event 0x%02x (%zu bytes) <- external\n", pkt[0], len - 2);
	for (;;) {
		mutex_lock(&f->lock);
		if (kfifo_avail(&f->events) >= len) {
			kfifo_in(&f->events, pkt, len);
			mutex_unlock(&f->lock);
			wake_up_interruptible(&f->wq);
			break;
		}
		mutex_unlock(&f->lock);
		if (!--tries) {
			pr_warn("%s queue full, packet dropped\n", is_event ? "event" : "ACL");
			break;
		}
		msleep(5);
	}
out:
	mutex_unlock(&emubt_sess_lock);
}

static void emubt_rx_loop(struct socket *sock, u8 *buf)
{
	for (;;) {
		size_t hlen, plen;
		u8 type;

		if (emubt_recv(sock, &type, 1))
			return;
		switch (type) {
		case H4_EVENT:	hlen = 2; break;
		case H4_ACL:	hlen = 4; break;
		case H4_SCO:	hlen = 3; break;
		case H4_ISO:	hlen = 4; break;
		default:
			pr_warn("unexpected H4 packet type 0x%02x from the external controller\n", type);
			return;
		}
		if (emubt_recv(sock, buf, hlen))
			return;
		switch (type) {
		case H4_EVENT:	plen = buf[1]; break;
		case H4_SCO:	plen = buf[2]; break;
		case H4_ACL:	plen = get_unaligned_le16(buf + 2); break;
		default:	plen = get_unaligned_le16(buf + 2) & 0x3fff; break;
		}
		if (emubt_recv(sock, buf + hlen, plen))
			return;
		if (type == H4_EVENT)
			emubt_deliver(true, buf, hlen + plen);
		else if (type == H4_ACL)
			emubt_deliver(false, buf, hlen + plen);
		/* SCO / ISO: the SMD transport of this device has no channel for them */
	}
}

/* the external controller went away while the stack was using it */
static void emubt_link_lost(void)
{
	static const u8 code = 0x00;
	struct emubt_file *f;

	mutex_lock(&emubt_sess_lock);
	f = emubt_cmd_sess;
	if (f && external) {
		external = false;
		emubt_drop_until_reset = false;
		mutex_lock(&f->lock);
		emubt_event(f, EVT_HARDWARE_ERROR, &code, 1);
		mutex_unlock(&f->lock);
		wake_up_interruptible(&f->wq);
		pr_info("Hardware Error sent to the Bluetooth stack, built-in controller takes over\n");
	}
	external = false;
	mutex_unlock(&emubt_sess_lock);
}

static struct socket *emubt_connect(void)
{
	struct sockaddr_in sin = {
		.sin_family = AF_INET,
		.sin_addr.s_addr = emubt_host_addr,
		.sin_port = htons(emubt_host_port),
	};
	struct socket *sock;
	int one = 1;
	int err;

	err = sock_create_kern(PF_INET, SOCK_STREAM, IPPROTO_TCP, &sock);
	if (err)
		return ERR_PTR(err);
	sock->sk->sk_sndtimeo = 5 * HZ;		/* also bounds connect() */
	err = kernel_connect(sock, (struct sockaddr *)&sin, sizeof(sin), 0);
	if (err) {
		sock_release(sock);
		return ERR_PTR(err);
	}
	kernel_setsockopt(sock, SOL_TCP, TCP_NODELAY, (char *)&one, sizeof(one));
	return sock;
}

static int emubt_link_thread(void *arg)
{
	u8 *buf = kmalloc(4 + 65535, GFP_KERNEL);

	if (!buf)
		return -ENOMEM;
	while (!kthread_should_stop()) {
		struct socket *sock = emubt_connect();

		if (IS_ERR(sock)) {
			/* no network yet, or nothing is listening on the PC */
			msleep_interruptible(3000);
			continue;
		}
		mutex_lock(&emubt_tx_lock);
		emubt_sock = sock;
		mutex_unlock(&emubt_tx_lock);
		connected = true;
		pr_info("connected to the external controller %s\n", host);

		emubt_rx_loop(sock, buf);

		connected = false;
		mutex_lock(&emubt_tx_lock);
		emubt_sock = NULL;
		mutex_unlock(&emubt_tx_lock);
		sock_release(sock);
		pr_info("connection to the external controller %s lost\n", host);
		emubt_link_lost();
		msleep_interruptible(2000);
	}
	kfree(buf);
	return 0;
}

static int emubt_parse_host(void)
{
	const char *end;
	unsigned int port;

	if (!host || !*host)
		return 0;
	if (!in4_pton(host, -1, (u8 *)&emubt_host_addr, ':', &end) || *end != ':' ||
	    kstrtouint(end + 1, 10, &port) || !port || port > 65535) {
		pr_err("bad host \"%s\" (expected a.b.c.d:port)\n", host);
		return -EINVAL;
	}
	emubt_host_port = port;
	return 1;
}

/* ---- commands ------------------------------------------------------------ */

/* commands that are answered with Command Status; they need a connection
 * that can never exist here */
static bool emubt_is_connection_cmd(u16 opcode)
{
	switch (opcode) {
	case 0x0406:	/* Disconnect */
	case 0x0409:	/* Accept Connection Request */
	case 0x040a:	/* Reject Connection Request */
	case 0x040f:	/* Change Connection Packet Type */
	case 0x0411:	/* Authentication Requested */
	case 0x0413:	/* Set Connection Encryption */
	case 0x0415:	/* Change Connection Link Key */
	case 0x041b:	/* Read Remote Supported Features */
	case 0x041c:	/* Read Remote Extended Features */
	case 0x041d:	/* Read Remote Version Information */
	case 0x041f:	/* Read Clock Offset */
	case 0x0428:	/* Setup Synchronous Connection */
	case 0x0429:	/* Accept Synchronous Connection Request */
	case 0x042a:	/* Reject Synchronous Connection Request */
	case 0x0801:	/* Hold Mode */
	case 0x0803:	/* Sniff Mode */
	case 0x0804:	/* Exit Sniff Mode */
	case 0x0807:	/* QoS Setup */
	case 0x080b:	/* Switch Role */
	case 0x2013:	/* LE Connection Update */
	case 0x2016:	/* LE Read Remote Used Features */
	case 0x2019:	/* LE Start Encryption */
		return true;
	}
	return false;
}

static void emubt_command(struct emubt_file *f, u16 opcode, const u8 *p, u8 plen)
{
	u8 r[252];

	memset(r, 0, sizeof(r));
	if (debug)
		pr_info("command 0x%04x (%u bytes) from %s -> built-in\n", opcode, plen, current->comm);

	/* vendor specific commands (firmware download, Qualcomm / Google
	 * extensions): this controller has none */
	if ((opcode >> 10) == 0x3f) {
		emubt_complete(f, opcode, ERR_UNKNOWN_COMMAND, r, 12);
		return;
	}
	if (emubt_is_connection_cmd(opcode)) {
		emubt_status(f, opcode, ERR_NO_CONNECTION);
		return;
	}

	mutex_lock(&emubt_state_lock);
	switch (opcode) {
	/* ---- link control */
	case 0x0401:	/* Inquiry: nothing is ever found */
		emubt_status(f, opcode, 0);
		emubt_event(f, EVT_INQUIRY_COMPLETE, r, 1);
		break;
	case 0x0405:	/* Create Connection: page timeout */
		emubt_status(f, opcode, 0);
		r[0] = ERR_PAGE_TIMEOUT;
		if (plen >= 6)
			memcpy(r + 3, p, 6);
		r[9] = 0x01;			/* ACL */
		emubt_event(f, EVT_CONN_COMPLETE, r, 11);
		break;
	case 0x0408:	/* Create Connection Cancel */
	case 0x041a:	/* Remote Name Request Cancel */
		if (plen >= 6)
			memcpy(r, p, 6);
		emubt_complete(f, opcode, ERR_NO_CONNECTION, r, 6);
		break;
	case 0x0419:	/* Remote Name Request: page timeout */
		emubt_status(f, opcode, 0);
		r[0] = ERR_PAGE_TIMEOUT;
		if (plen >= 6)
			memcpy(r + 1, p, 6);
		emubt_event(f, EVT_REMOTE_NAME, r, 255);
		break;

	/* ---- controller & baseband */
	case 0x0c03:	/* Reset */
		emubt_reset_state();
		emubt_complete(f, opcode, 0, NULL, 0);
		break;
	case 0x0c13:	/* Change Local Name */
		memset(emubt_name, 0, sizeof(emubt_name));
		memcpy(emubt_name, p, min_t(size_t, plen, EMUBT_NAME_LEN));
		emubt_complete(f, opcode, 0, NULL, 0);
		break;
	case 0x0c14:	/* Read Local Name */
		emubt_complete(f, opcode, 0, emubt_name, EMUBT_NAME_LEN);
		break;
	case 0x0c19:	/* Read Scan Enable */
		r[0] = emubt_scan_enable;
		emubt_complete(f, opcode, 0, r, 1);
		break;
	case 0x0c1a:	/* Write Scan Enable */
		if (plen >= 1)
			emubt_scan_enable = p[0];
		emubt_complete(f, opcode, 0, NULL, 0);
		break;
	case 0x0c23:	/* Read Class of Device */
		emubt_complete(f, opcode, 0, emubt_cod, 3);
		break;
	case 0x0c24:	/* Write Class of Device */
		if (plen >= 3)
			memcpy(emubt_cod, p, 3);
		emubt_complete(f, opcode, 0, NULL, 0);
		break;
	case 0x0c56:	/* Write Simple Pairing Mode */
		if (plen >= 1)
			emubt_ssp_host = p[0];
		emubt_complete(f, opcode, 0, NULL, 0);
		break;
	case 0x0c6d:	/* Write LE Host Support */
		if (plen >= 2) {
			emubt_le_host = p[0];
			emubt_le_simul_host = p[1];
		}
		emubt_complete(f, opcode, 0, NULL, 0);
		break;

	/* ---- informational parameters */
	case 0x1001:	/* Read Local Version Information: Bluetooth 4.0 */
		r[0] = 0x06;			/* HCI version */
		r[3] = 0x06;			/* LMP version */
		r[4] = 0x1d;			/* manufacturer: Qualcomm */
		emubt_complete(f, opcode, 0, r, 8);
		break;
	case 0x1002:	/* Read Local Supported Commands: everything up to 4.0 */
		memset(r, 0xff, 29);
		emubt_complete(f, opcode, 0, r, 64);
		break;
	case 0x1003:	/* Read Local Supported Features */
		emubt_complete(f, opcode, 0, emubt_features, 8);
		break;
	case 0x1004:	/* Read Local Extended Features */
		r[0] = plen >= 1 ? p[0] : 0;	/* page */
		r[1] = 1;			/* maximum page */
		if (r[0] == 0)
			memcpy(r + 2, emubt_features, 8);
		else if (r[0] == 1)
			r[2] = (emubt_ssp_host ? 0x01 : 0) | (emubt_le_host ? 0x02 : 0) |
			       (emubt_le_simul_host ? 0x04 : 0);
		emubt_complete(f, opcode, 0, r, 10);
		break;
	case 0x1005:	/* Read Buffer Size */
		r[0] = 0xfd; r[1] = 0x03;	/* ACL packet length 1021 */
		r[2] = 60;			/* SCO packet length */
		r[3] = 8;			/* ACL packets */
		r[5] = 8;			/* SCO packets */
		emubt_complete(f, opcode, 0, r, 7);
		break;
	case 0x1009:	/* Read BD_ADDR */
		emubt_complete(f, opcode, 0, emubt_addr, 6);
		break;

	/* ---- LE controller */
	case 0x2002:	/* LE Read Buffer Size */
		r[0] = 27;			/* LE ACL packet length */
		r[2] = 8;			/* LE ACL packets */
		emubt_complete(f, opcode, 0, r, 3);
		break;
	case 0x2003:	/* LE Read Local Supported Features: LE encryption */
		r[0] = 0x01;
		emubt_complete(f, opcode, 0, r, 8);
		break;
	case 0x2007:	/* LE Read Advertising Channel TX Power */
		emubt_complete(f, opcode, 0, r, 1);
		break;
	case 0x200d:	/* LE Create Connection: stays pending until cancelled */
		emubt_le_connecting = true;
		emubt_status(f, opcode, 0);
		break;
	case 0x200e:	/* LE Create Connection Cancel */
		if (!emubt_le_connecting) {
			emubt_complete(f, opcode, ERR_CMD_DISALLOWED, NULL, 0);
			break;
		}
		emubt_le_connecting = false;
		emubt_complete(f, opcode, 0, NULL, 0);
		r[0] = 0x01;			/* LE Connection Complete */
		r[1] = ERR_NO_CONNECTION;
		emubt_event(f, EVT_LE_META, r, 19);
		break;
	case 0x200f:	/* LE Read White List Size */
		r[0] = 16;
		emubt_complete(f, opcode, 0, r, 1);
		break;
	case 0x2017:	/* LE Encrypt */
		if (plen >= 32)
			emubt_le_encrypt(p, p + 16, r);
		emubt_complete(f, opcode, 0, r, 16);
		break;
	case 0x2018:	/* LE Rand */
		get_random_bytes(r, 8);
		emubt_complete(f, opcode, 0, r, 8);
		break;
	case 0x201c:	/* LE Read Supported States */
		memset(r, 0xff, 5);
		r[5] = 0x03;
		emubt_complete(f, opcode, 0, r, 8);
		break;

	default:
		/* everything else (event masks, timeouts, scan and advertising
		 * parameters, ...) is accepted; "read" commands get zeros */
		emubt_complete(f, opcode, 0, r, 12);
		break;
	}
	mutex_unlock(&emubt_state_lock);
}

/* ---- file operations ----------------------------------------------------- */

static struct miscdevice emubt_cmd_misc, emubt_acl_misc;

static int emubt_open(struct inode *inode, struct file *file)
{
	bool is_cmd = file->private_data == &emubt_cmd_misc;
	struct emubt_file *f;

	f = kzalloc(sizeof(*f), GFP_KERNEL);
	if (!f)
		return -ENOMEM;
	f->pkt = kmalloc(4 + EMUBT_ACL_MAX, GFP_KERNEL);
	if (!f->pkt || kfifo_alloc(&f->events, EMUBT_FIFO_SIZE, GFP_KERNEL)) {
		kfree(f->pkt);
		kfree(f);
		return -ENOMEM;
	}
	f->is_cmd = is_cmd;
	mutex_init(&f->lock);
	init_waitqueue_head(&f->wq);
	file->private_data = f;

	/* this session owns the chip now; it starts on the built-in controller
	 * and may move to the external one with its first HCI Reset */
	mutex_lock(&emubt_sess_lock);
	if (is_cmd) {
		emubt_cmd_sess = f;
		external = false;
		emubt_drop_until_reset = false;
	} else {
		emubt_acl_sess = f;
	}
	mutex_unlock(&emubt_sess_lock);
	return nonseekable_open(inode, file);
}

static int emubt_release(struct inode *inode, struct file *file)
{
	static const u8 reset[3] = { OP_RESET & 0xff, OP_RESET >> 8, 0 };
	struct emubt_file *f = file->private_data;

	mutex_lock(&emubt_sess_lock);
	if (emubt_cmd_sess == f) {
		emubt_cmd_sess = NULL;
		/* the stack is gone (Bluetooth off or crashed): stop advertising,
		 * scanning and all connections on the external controller */
		if (external)
			emubt_send(H4_COMMAND, reset, sizeof(reset));
		external = false;
	}
	if (emubt_acl_sess == f)
		emubt_acl_sess = NULL;
	mutex_unlock(&emubt_sess_lock);

	kfifo_free(&f->events);
	kfree(f->pkt);
	kfree(f);
	return 0;
}

static ssize_t emubt_read(struct file *file, char __user *buf, size_t count,
			  loff_t *ppos)
{
	struct emubt_file *f = file->private_data;
	unsigned int copied = 0;
	int ret;

	for (;;) {
		mutex_lock(&f->lock);
		ret = kfifo_to_user(&f->events, buf, count, &copied);
		mutex_unlock(&f->lock);
		if (ret)
			return ret;
		if (copied || !count)
			return copied;
		if (file->f_flags & O_NONBLOCK)
			return -EAGAIN;
		ret = wait_event_interruptible(f->wq, !kfifo_is_empty(&f->events));
		if (ret)
			return ret;
	}
}

/* one HCI command from the stack (f->lock held) */
static void emubt_command_in(struct emubt_file *f, u16 opcode, u8 *pkt, u8 plen)
{
	bool mine = f == ACCESS_ONCE(emubt_cmd_sess);

	if (opcode == OP_RESET && mine) {
		bool use = connected;

		if (use != external)
			pr_info("Bluetooth stack now uses the %s controller\n",
				use ? "external" : "built-in");
		external = use;
		emubt_drop_until_reset = use;
	}
	if (external && mine) {
		if (opcode == OP_SET_EVENT_FILTER) {
			/*
			 * RootCanal (inside netsimd) aborts on the filter types it
			 * does not implement, e.g. the inquiry result filter that
			 * bluedroid sets before every device search.  Bluedroid only
			 * ever asks for "all devices", which is what a controller
			 * does without any filter, so the command is answered here.
			 */
			if (debug)
				pr_info("command 0x%04x (Set Event Filter, type %u) answered locally\n",
					opcode, plen ? pkt[3] : 0);
			emubt_complete(f, opcode, 0, NULL, 0);
			return;
		}
		/*
		 * Bluedroid advertises with a random address.  Newer phones take
		 * that for a second dual mode device, and the CLOVA app then pages
		 * (BR/EDR, SPP) the random address, which nobody answers.  With the
		 * public address LE and BR/EDR are one device, as the app expects.
		 * Byte 5 of the parameters is Own_Address_Type (0 = public).
		 */
		if (opcode == OP_LE_SET_ADV_PARAMS && plen >= 6)
			pkt[3 + 5] = 0;
		if (debug)
			pr_info("command 0x%04x (%u bytes) -> external\n", opcode, plen);
		if (!emubt_send(H4_COMMAND, pkt, 3 + plen))
			return;
		/* the connection has just failed: emubt_link_lost() reports it */
		return;
	}
	emubt_command(f, opcode, pkt + 3, plen);
}

static ssize_t emubt_write(struct file *file, const char __user *buf,
			   size_t count, loff_t *ppos)
{
	struct emubt_file *f = file->private_data;
	const size_t hdr = f->is_cmd ? 3 : 4;
	size_t done = 0;

	mutex_lock(&f->lock);
	while (done < count) {
		size_t want, n, plen;

		if (f->skip) {
			n = min(f->skip, count - done);
			f->skip -= n;
			done += n;
			continue;
		}
		/* header first, then the parameters / payload */
		if (f->pkt_len < hdr)
			want = hdr;
		else
			want = hdr + (f->is_cmd ? f->pkt[2] : get_unaligned_le16(f->pkt + 2));
		n = min(want - f->pkt_len, count - done);
		if (copy_from_user(f->pkt + f->pkt_len, buf + done, n)) {
			mutex_unlock(&f->lock);
			return -EFAULT;
		}
		f->pkt_len += n;
		done += n;
		if (f->pkt_len < hdr)
			continue;
		plen = f->is_cmd ? f->pkt[2] : get_unaligned_le16(f->pkt + 2);
		if (plen > EMUBT_ACL_MAX) {
			pr_warn("ACL packet of %zu bytes dropped\n", plen);
			f->skip = plen;
			f->pkt_len = 0;
			continue;
		}
		if (f->pkt_len < hdr + plen)
			continue;
		if (f->is_cmd)
			emubt_command_in(f, get_unaligned_le16(f->pkt), f->pkt, plen);
		else if (external && f == ACCESS_ONCE(emubt_acl_sess))
			emubt_send(H4_ACL, f->pkt, hdr + plen);
		/* else: ACL data for the built-in controller, nobody to send it to */
		f->pkt_len = 0;
	}
	mutex_unlock(&f->lock);
	wake_up_interruptible(&f->wq);
	return count;
}

static unsigned int emubt_poll(struct file *file, poll_table *wait)
{
	struct emubt_file *f = file->private_data;
	unsigned int mask = POLLOUT | POLLWRNORM;

	poll_wait(file, &f->wq, wait);
	if (!kfifo_is_empty(&f->events))
		mask |= POLLIN | POLLRDNORM;
	return mask;
}

/*
 * libbt-vendor treats the SMD channels like a serial port (tcflush,
 * tcgetattr, cfmakeraw, tcsetattr).  Accept the terminal ioctls.
 */
static long emubt_ioctl(struct file *file, unsigned int cmd, unsigned long arg)
{
	struct emubt_file *f = file->private_data;
	struct termios t;
	int val;

	switch (cmd) {
	case TCGETS:
		memset(&t, 0, sizeof(t));
		t.c_cflag = B115200 | CS8 | CREAD | CLOCAL | CRTSCTS;
		return copy_to_user((void __user *)arg, &t, sizeof(t)) ? -EFAULT : 0;
	case TCFLSH:
		mutex_lock(&f->lock);
		kfifo_reset(&f->events);
		f->pkt_len = 0;
		f->skip = 0;
		mutex_unlock(&f->lock);
		return 0;
	case TIOCMGET:
		/*
		 * The real smd_tty driver reports a restart of the wireless
		 * subsystem through TIOCM_OUT1 / TIOCM_OUT2.  Bluedroid checks
		 * these bits before every command ("userial_device in reset")
		 * and does not initialise its variable, so the value must
		 * really be written: modem lines up, never in reset.
		 */
		val = TIOCM_DSR | TIOCM_CTS | TIOCM_CAR | TIOCM_DTR | TIOCM_RTS;
		return put_user(val, (int __user *)arg);
	case TIOCMSET:
	case TIOCMBIS:
	case TIOCMBIC:
		return 0;
	case FIONREAD:	/* == TIOCINQ */
		mutex_lock(&f->lock);
		val = kfifo_len(&f->events);
		mutex_unlock(&f->lock);
		return put_user(val, (int __user *)arg);
	case TIOCOUTQ:
		val = 0;
		return put_user(val, (int __user *)arg);
	}
	if (_IOC_TYPE(cmd) == 'T')
		return 0;
	return -ENOTTY;
}

static const struct file_operations emubt_fops = {
	.owner		= THIS_MODULE,
	.open		= emubt_open,
	.release	= emubt_release,
	.read		= emubt_read,
	.write		= emubt_write,
	.poll		= emubt_poll,
	.unlocked_ioctl	= emubt_ioctl,
	.compat_ioctl	= emubt_ioctl,	/* the Bluetooth app is a 32-bit process */
	.llseek		= no_llseek,
};

static struct miscdevice emubt_cmd_misc = {
	.minor	= MISC_DYNAMIC_MINOR,
	.name	= "smd3",
	.fops	= &emubt_fops,
};

static struct miscdevice emubt_acl_misc = {
	.minor	= MISC_DYNAMIC_MINOR,
	.name	= "smd2",
	.fops	= &emubt_fops,
};

static int __init emubt_init(void)
{
	unsigned int a[6];
	int i, err;

	if (sscanf(bdaddr, "%x:%x:%x:%x:%x:%x", &a[0], &a[1], &a[2], &a[3], &a[4], &a[5]) != 6) {
		pr_err("bad bdaddr \"%s\"\n", bdaddr);
		return -EINVAL;
	}
	for (i = 0; i < 6; i++)
		emubt_addr[i] = a[5 - i];
	emubt_reset_state();

	err = misc_register(&emubt_cmd_misc);
	if (err)
		return err;
	err = misc_register(&emubt_acl_misc);
	if (err) {
		misc_deregister(&emubt_cmd_misc);
		return err;
	}
	pr_info("virtual Bluetooth controller %s on /dev/smd3, /dev/smd2\n", bdaddr);

	if (emubt_parse_host() > 0) {
		emubt_task = kthread_run(emubt_link_thread, NULL, "emubt");
		if (IS_ERR(emubt_task)) {
			emubt_task = NULL;
			pr_err("cannot start the link thread\n");
		} else {
			pr_info("external controller: %s (HCI H4 over TCP)\n", host);
		}
	}
	return 0;
}

static void __exit emubt_exit(void)
{
	if (emubt_task) {
		mutex_lock(&emubt_tx_lock);
		if (emubt_sock)
			kernel_sock_shutdown(emubt_sock, SHUT_RDWR);
		mutex_unlock(&emubt_tx_lock);
		kthread_stop(emubt_task);
	}
	misc_deregister(&emubt_acl_misc);
	misc_deregister(&emubt_cmd_misc);
}

module_init(emubt_init);
module_exit(emubt_exit);

MODULE_DESCRIPTION("Clova Desk emulator virtual Bluetooth controller");
MODULE_LICENSE("GPL v2");
