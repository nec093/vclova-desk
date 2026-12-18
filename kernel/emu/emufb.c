/*
 * emufb - Clova Desk emulator framebuffer
 *
 * A plain RAM framebuffer for running the Clova Desk Android userspace under
 * QEMU's "virt" machine.  Linux 3.18 has no virtio-gpu driver, so instead we
 * hand a physically contiguous buffer to QEMU's "ramfb" device through the
 * fw_cfg DMA interface.  QEMU then shows that buffer in its window.
 *
 * If no ramfb device is present the driver still registers /dev/fb0, so the
 * screen can be read through adb (screencap).
 *
 * The pixel layout is fixed to what Android's gralloc.default expects for a
 * 32bpp framebuffer: bytes R,G,B,X in memory (DRM_FORMAT_XBGR8888).
 *
 * Licensed under GPL-2.0.
 */
#define pr_fmt(fmt) "emufb: " fmt

#include <linux/module.h>
#include <linux/kernel.h>
#include <linux/init.h>
#include <linux/errno.h>
#include <linux/string.h>
#include <linux/slab.h>
#include <linux/mm.h>
#include <linux/fb.h>
#include <linux/io.h>
#include <linux/of.h>
#include <linux/of_address.h>
#include <linux/delay.h>
#include <linux/platform_device.h>

static unsigned int width = 1024;
module_param(width, uint, 0444);
static unsigned int height = 600;
module_param(height, uint, 0444);
/* physical size in mm (7 inch panel) */
static unsigned int width_mm = 154;
module_param(width_mm, uint, 0444);
static unsigned int height_mm = 90;
module_param(height_mm, uint, 0444);
/* 1: bytes B,G,R,X (DRM_FORMAT_XRGB8888) for QEMU builds without XBGR support */
static bool bgr;
module_param(bgr, bool, 0444);

/* ---- QEMU fw_cfg (MMIO flavour) ---------------------------------------- */

#define FW_CFG_SIGNATURE	0x00
#define FW_CFG_ID		0x01
#define FW_CFG_FILE_DIR		0x19

#define FW_CFG_REG_DATA		0x00
#define FW_CFG_REG_SEL		0x08
#define FW_CFG_REG_DMA		0x10

#define FW_CFG_DMA_CTL_ERROR	0x01
#define FW_CFG_DMA_CTL_READ	0x02
#define FW_CFG_DMA_CTL_SKIP	0x04
#define FW_CFG_DMA_CTL_SELECT	0x08
#define FW_CFG_DMA_CTL_WRITE	0x10

struct fw_cfg_dma_access {
	__be32 control;
	__be32 length;
	__be64 address;
} __packed;

struct fw_cfg_file {
	__be32 size;
	__be16 select;
	__be16 reserved;
	char name[56];
} __packed;

struct ramfb_cfg {
	__be64 addr;
	__be32 fourcc;
	__be32 flags;
	__be32 width;
	__be32 height;
	__be32 stride;
} __packed;

#define FOURCC(a, b, c, d) ((u32)(a) | ((u32)(b) << 8) | ((u32)(c) << 16) | ((u32)(d) << 24))
#define DRM_FORMAT_XRGB8888	FOURCC('X', 'R', '2', '4')	/* bytes B,G,R,X */
#define DRM_FORMAT_XBGR8888	FOURCC('X', 'B', '2', '4')	/* bytes R,G,B,X */

static void fw_cfg_read(void __iomem *base, u16 key, void *buf, size_t len)
{
	u8 *p = buf;

	iowrite16be(key, base + FW_CFG_REG_SEL);
	while (len--)
		*p++ = ioread8(base + FW_CFG_REG_DATA);
}

/* continue reading from the currently selected item */
static void fw_cfg_read_more(void __iomem *base, void *buf, size_t len)
{
	u8 *p = buf;

	while (len--)
		*p++ = ioread8(base + FW_CFG_REG_DATA);
}

static int fw_cfg_find_file(void __iomem *base, const char *name, u16 *select)
{
	struct fw_cfg_file f;
	__be32 count_be;
	u32 count, i;

	fw_cfg_read(base, FW_CFG_FILE_DIR, &count_be, sizeof(count_be));
	count = be32_to_cpu(count_be);
	for (i = 0; i < count && i < 4096; i++) {
		fw_cfg_read_more(base, &f, sizeof(f));
		f.name[sizeof(f.name) - 1] = 0;
		if (!strcmp(f.name, name)) {
			*select = be16_to_cpu(f.select);
			return 0;
		}
	}
	return -ENOENT;
}

static int fw_cfg_dma_write(void __iomem *base, u16 select, void *data, u32 len)
{
	struct fw_cfg_dma_access *d;
	phys_addr_t pa;
	int tries = 1000, ret = 0;

	/* kmalloc memory is in the linear map, so virt_to_phys() is valid */
	d = kzalloc(sizeof(*d), GFP_KERNEL);
	if (!d)
		return -ENOMEM;
	d->address = cpu_to_be64(virt_to_phys(data));
	d->length = cpu_to_be32(len);
	d->control = cpu_to_be32(((u32)select << 16) | FW_CFG_DMA_CTL_SELECT |
				 FW_CFG_DMA_CTL_WRITE);
	pa = virt_to_phys(d);
	wmb();
	iowrite32be((u32)((u64)pa >> 32), base + FW_CFG_REG_DMA);
	iowrite32be((u32)pa, base + FW_CFG_REG_DMA + 4);
	while ((be32_to_cpu(ACCESS_ONCE(d->control)) & ~FW_CFG_DMA_CTL_ERROR) && --tries)
		msleep(1);
	if (!tries || (be32_to_cpu(d->control) & FW_CFG_DMA_CTL_ERROR))
		ret = -EIO;
	kfree(d);
	return ret;
}

static int emufb_setup_ramfb(phys_addr_t fb_phys, u32 stride)
{
	struct device_node *np;
	struct ramfb_cfg *cfg;
	void __iomem *base;
	char sig[4];
	__le32 id;
	u16 select;
	int ret;

	np = of_find_compatible_node(NULL, NULL, "qemu,fw-cfg-mmio");
	if (!np)
		return -ENODEV;
	base = of_iomap(np, 0);
	of_node_put(np);
	if (!base)
		return -ENOMEM;

	fw_cfg_read(base, FW_CFG_SIGNATURE, sig, sizeof(sig));
	if (memcmp(sig, "QEMU", 4)) {
		ret = -ENODEV;
		goto out;
	}
	fw_cfg_read(base, FW_CFG_ID, &id, sizeof(id));
	if (!(le32_to_cpu(id) & 2)) {
		pr_warn("fw_cfg has no DMA interface\n");
		ret = -ENODEV;
		goto out;
	}
	ret = fw_cfg_find_file(base, "etc/ramfb", &select);
	if (ret) {
		pr_info("no ramfb device (add '-device ramfb' to QEMU for a window)\n");
		goto out;
	}

	cfg = kzalloc(sizeof(*cfg), GFP_KERNEL);
	if (!cfg) {
		ret = -ENOMEM;
		goto out;
	}
	cfg->addr = cpu_to_be64(fb_phys);
	cfg->fourcc = cpu_to_be32(bgr ? DRM_FORMAT_XRGB8888 : DRM_FORMAT_XBGR8888);
	cfg->flags = 0;
	cfg->width = cpu_to_be32(width);
	cfg->height = cpu_to_be32(height);
	cfg->stride = cpu_to_be32(stride);
	ret = fw_cfg_dma_write(base, select, cfg, sizeof(*cfg));
	kfree(cfg);
	if (!ret)
		pr_info("ramfb configured: %ux%u at %pa\n", width, height, &fb_phys);
out:
	iounmap(base);
	return ret;
}

/* ---- fbdev ------------------------------------------------------------- */

static u32 emufb_palette[16];

static void emufb_fix_var(struct fb_var_screeninfo *var)
{
	var->xres = var->xres_virtual = width;
	var->yres = var->yres_virtual = height;
	var->xoffset = var->yoffset = 0;
	var->bits_per_pixel = 32;
	var->grayscale = 0;
	var->red.offset = bgr ? 16 : 0;
	var->red.length = 8;
	var->green.offset = 8;
	var->green.length = 8;
	var->blue.offset = bgr ? 0 : 16;
	var->blue.length = 8;
	var->transp.offset = 24;
	var->transp.length = 0;
	var->red.msb_right = var->green.msb_right = 0;
	var->blue.msb_right = var->transp.msb_right = 0;
	var->width = width_mm;
	var->height = height_mm;
	var->vmode = FB_VMODE_NONINTERLACED;
	/* 60 Hz so that userspace computes a sane refresh rate */
	var->pixclock = 1000000000 / ((width + 16) * (height + 16)) * 1000 / 60;
	var->left_margin = var->right_margin = 8;
	var->upper_margin = var->lower_margin = 8;
	var->hsync_len = var->vsync_len = 0;
}

static int emufb_check_var(struct fb_var_screeninfo *var, struct fb_info *info)
{
	/* fixed mode: whatever userspace asks for, report what we have */
	emufb_fix_var(var);
	return 0;
}

static int emufb_set_par(struct fb_info *info)
{
	return 0;
}

static int emufb_setcolreg(unsigned regno, unsigned red, unsigned green,
			   unsigned blue, unsigned transp, struct fb_info *info)
{
	if (regno >= 16)
		return -EINVAL;
	red >>= 8;
	green >>= 8;
	blue >>= 8;
	emufb_palette[regno] = (red << info->var.red.offset) |
			       (green << info->var.green.offset) |
			       (blue << info->var.blue.offset);
	return 0;
}

static int emufb_pan_display(struct fb_var_screeninfo *var, struct fb_info *info)
{
	return (var->xoffset || var->yoffset) ? -EINVAL : 0;
}

static int emufb_blank(int blank, struct fb_info *info)
{
	return 0;
}

static int emufb_mmap(struct fb_info *info, struct vm_area_struct *vma)
{
	unsigned long size = vma->vm_end - vma->vm_start;
	unsigned long off = vma->vm_pgoff << PAGE_SHIFT;

	if (off > info->fix.smem_len || size > info->fix.smem_len - off)
		return -EINVAL;
	return remap_pfn_range(vma, vma->vm_start,
			       (info->fix.smem_start + off) >> PAGE_SHIFT,
			       size, vma->vm_page_prot);
}

static struct fb_ops emufb_ops = {
	.owner		= THIS_MODULE,
	.fb_check_var	= emufb_check_var,
	.fb_set_par	= emufb_set_par,
	.fb_setcolreg	= emufb_setcolreg,
	.fb_pan_display	= emufb_pan_display,
	.fb_blank	= emufb_blank,
	.fb_fillrect	= cfb_fillrect,
	.fb_copyarea	= cfb_copyarea,
	.fb_imageblit	= cfb_imageblit,
	.fb_mmap	= emufb_mmap,
};

static int __init emufb_init(void)
{
	struct fb_info *info;
	unsigned long size, vaddr;
	u32 stride;
	int ret;

	if (!of_find_compatible_node(NULL, NULL, "qemu,fw-cfg-mmio") &&
	    !of_machine_is_compatible("linux,dummy-virt"))
		return -ENODEV;

	if (!width || !height || width > 4096 || height > 4096)
		return -EINVAL;

	stride = width * 4;
	size = PAGE_ALIGN((unsigned long)stride * height);
	vaddr = __get_free_pages(GFP_KERNEL | __GFP_ZERO, get_order(size));
	if (!vaddr) {
		pr_err("cannot allocate %lu bytes of contiguous memory\n", size);
		return -ENOMEM;
	}

	info = framebuffer_alloc(0, NULL);
	if (!info) {
		ret = -ENOMEM;
		goto err_free;
	}

	strlcpy(info->fix.id, "emufb", sizeof(info->fix.id));
	info->fix.type = FB_TYPE_PACKED_PIXELS;
	info->fix.visual = FB_VISUAL_TRUECOLOR;
	info->fix.accel = FB_ACCEL_NONE;
	info->fix.line_length = stride;
	info->fix.smem_start = virt_to_phys((void *)vaddr);
	info->fix.smem_len = size;
	emufb_fix_var(&info->var);
	info->var.activate = FB_ACTIVATE_NOW;

	info->fbops = &emufb_ops;
	info->flags = FBINFO_DEFAULT | FBINFO_VIRTFB;
	info->screen_base = (char __iomem *)vaddr;
	info->screen_size = size;
	info->pseudo_palette = emufb_palette;

	ret = fb_alloc_cmap(&info->cmap, 256, 0);
	if (ret)
		goto err_release;

	ret = register_framebuffer(info);
	if (ret)
		goto err_cmap;

	if (emufb_setup_ramfb(info->fix.smem_start, stride))
		pr_info("running without a host display\n");

	pr_info("fb%d: %ux%u-32 (%s), %lu bytes at %#lx\n", info->node, width,
		height, bgr ? "BGRX" : "RGBX", size, info->fix.smem_start);
	return 0;

err_cmap:
	fb_dealloc_cmap(&info->cmap);
err_release:
	framebuffer_release(info);
err_free:
	free_pages(vaddr, get_order(size));
	return ret;
}
device_initcall(emufb_init);

MODULE_DESCRIPTION("Clova Desk emulator framebuffer (QEMU ramfb)");
MODULE_LICENSE("GPL");
