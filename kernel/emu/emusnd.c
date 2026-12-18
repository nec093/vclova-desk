/*
 * emusnd - ALSA sound card for the Clova Desk emulator
 *
 * QEMU's "virt" machine has no sound hardware a 3.18 kernel could drive, so
 * this card does not talk to hardware at all.  It is a clocked pipe:
 *
 *   playback PCM  ->  FIFO  ->  read(/dev/emusnd_out)
 *   capture  PCM  <-  FIFO  <-  write(/dev/emusnd_in)
 *
 * Both streams are fixed to S16_LE, 48000 Hz, stereo, so the byte streams on
 * the two character devices need no framing.  A tiny relay in the guest
 * ("cat") forwards them to/from virtio-serial ports, and the host side plays
 * and records them (see tools/ in the emulator directory).
 *
 * The stream position is advanced by an hrtimer, one period at a time, in the
 * same way as sound/drivers/dummy.c does in hrtimer mode.
 *
 * This file is licensed under the GPL v2.
 */
#include <linux/module.h>
#include <linux/init.h>
#include <linux/err.h>
#include <linux/platform_device.h>
#include <linux/hrtimer.h>
#include <linux/interrupt.h>
#include <linux/kfifo.h>
#include <linux/miscdevice.h>
#include <linux/mutex.h>
#include <linux/poll.h>
#include <linux/slab.h>
#include <linux/uaccess.h>
#include <linux/wait.h>
#include <linux/math64.h>
#include <sound/core.h>
#include <sound/pcm.h>
#include <sound/initval.h>

#define EMUSND_RATE		48000
#define EMUSND_CHANNELS		2
#define EMUSND_FIFO_BYTES	(1 << 16)	/* ~340 ms */

struct emusnd;

struct emusnd_stream {
	struct emusnd *chip;
	struct snd_pcm_substream *substream;
	struct hrtimer timer;
	struct tasklet_struct tasklet;
	atomic_t running;
	ktime_t period_time;
	snd_pcm_uframes_t pos;		/* frames, 0 <= pos < buffer_size */
};

struct emusnd {
	struct snd_card *card;
	struct emusnd_stream stream[2];	/* SNDRV_PCM_STREAM_PLAYBACK / _CAPTURE */

	/* playback -> /dev/emusnd_out: writer = tasklet, reader = read() */
	struct kfifo out_fifo;
	wait_queue_head_t out_wait;
	struct mutex out_mutex;
	atomic_t out_readers;

	/* /dev/emusnd_in -> capture: writer = write(), reader = tasklet */
	struct kfifo in_fifo;
	struct mutex in_mutex;
};

static struct emusnd *emusnd_chip;

/* ---- period processing ------------------------------------------------- */

static void emusnd_playback_period(struct emusnd *chip, const char *area,
				   size_t off, size_t len, size_t size)
{
	size_t first = min(len, size - off);

	/* nobody listens, or the listener is too slow: drop this period */
	if (!atomic_read(&chip->out_readers) || kfifo_avail(&chip->out_fifo) < len)
		return;
	kfifo_in(&chip->out_fifo, area + off, first);
	if (len > first)
		kfifo_in(&chip->out_fifo, area, len - first);
	wake_up_interruptible(&chip->out_wait);
}

static void emusnd_capture_period(struct emusnd *chip, char *area,
				  size_t off, size_t len, size_t size)
{
	size_t first = min(len, size - off);
	size_t got;

	got = kfifo_out(&chip->in_fifo, area + off, first);
	if (got < first)
		memset(area + off + got, 0, first - got);
	if (len > first) {
		got = kfifo_out(&chip->in_fifo, area, len - first);
		if (got < len - first)
			memset(area + got, 0, len - first - got);
	}
}

static void emusnd_tasklet(unsigned long data)
{
	struct emusnd_stream *s = (struct emusnd_stream *)data;
	struct snd_pcm_substream *ss = s->substream;
	struct snd_pcm_runtime *rt;
	size_t off, len, size;

	if (!ss || !atomic_read(&s->running))
		return;
	rt = ss->runtime;
	if (!rt || !rt->dma_area || !rt->buffer_size)
		return;

	off = frames_to_bytes(rt, s->pos);
	len = frames_to_bytes(rt, rt->period_size);
	size = frames_to_bytes(rt, rt->buffer_size);
	if (ss->stream == SNDRV_PCM_STREAM_PLAYBACK)
		emusnd_playback_period(s->chip, rt->dma_area, off, len, size);
	else
		emusnd_capture_period(s->chip, rt->dma_area, off, len, size);

	s->pos = (s->pos + rt->period_size) % rt->buffer_size;
	snd_pcm_period_elapsed(ss);
}

static enum hrtimer_restart emusnd_timer(struct hrtimer *timer)
{
	struct emusnd_stream *s = container_of(timer, struct emusnd_stream, timer);

	if (!atomic_read(&s->running))
		return HRTIMER_NORESTART;
	tasklet_schedule(&s->tasklet);
	hrtimer_forward_now(timer, s->period_time);
	return HRTIMER_RESTART;
}

/* ---- PCM ops ----------------------------------------------------------- */

static struct snd_pcm_hardware emusnd_hw = {
	.info			= SNDRV_PCM_INFO_INTERLEAVED |
				  SNDRV_PCM_INFO_BLOCK_TRANSFER,
	.formats		= SNDRV_PCM_FMTBIT_S16_LE,
	.rates			= SNDRV_PCM_RATE_48000,
	.rate_min		= EMUSND_RATE,
	.rate_max		= EMUSND_RATE,
	.channels_min		= EMUSND_CHANNELS,
	.channels_max		= EMUSND_CHANNELS,
	.buffer_bytes_max	= 256 * 1024,
	/* >= 20 ms: the USB audio HAL then uses 20 ms periods and AudioFlinger
	 * runs without its 5 ms FastMixer thread, which only glitches under
	 * emulation */
	.period_bytes_min	= 960 * 4,
	.period_bytes_max	= 16 * 1024,
	.periods_min		= 2,
	.periods_max		= 1024,
};

static int emusnd_pcm_open(struct snd_pcm_substream *ss)
{
	struct emusnd *chip = snd_pcm_substream_chip(ss);
	struct emusnd_stream *s = &chip->stream[ss->stream];

	ss->runtime->hw = emusnd_hw;
	ss->runtime->private_data = s;
	s->substream = ss;
	s->pos = 0;
	atomic_set(&s->running, 0);
	return snd_pcm_hw_constraint_integer(ss->runtime, SNDRV_PCM_HW_PARAM_PERIODS);
}

static void emusnd_stream_sync(struct emusnd_stream *s)
{
	atomic_set(&s->running, 0);
	hrtimer_cancel(&s->timer);
	tasklet_kill(&s->tasklet);
}

static int emusnd_pcm_close(struct snd_pcm_substream *ss)
{
	struct emusnd_stream *s = ss->runtime->private_data;

	emusnd_stream_sync(s);
	s->substream = NULL;
	return 0;
}

static int emusnd_pcm_hw_params(struct snd_pcm_substream *ss,
				struct snd_pcm_hw_params *params)
{
	return snd_pcm_lib_alloc_vmalloc_buffer(ss, params_buffer_bytes(params));
}

static int emusnd_pcm_hw_free(struct snd_pcm_substream *ss)
{
	emusnd_stream_sync(ss->runtime->private_data);
	return snd_pcm_lib_free_vmalloc_buffer(ss);
}

static int emusnd_pcm_prepare(struct snd_pcm_substream *ss)
{
	struct emusnd_stream *s = ss->runtime->private_data;
	struct snd_pcm_runtime *rt = ss->runtime;
	u64 nsecs;

	emusnd_stream_sync(s);
	s->pos = 0;
	nsecs = div_u64((u64)rt->period_size * NSEC_PER_SEC, rt->rate);
	s->period_time = ns_to_ktime(nsecs);
	if (ss->stream == SNDRV_PCM_STREAM_CAPTURE)
		kfifo_reset_out(&s->chip->in_fifo);	/* start with fresh input */
	return 0;
}

static int emusnd_pcm_trigger(struct snd_pcm_substream *ss, int cmd)
{
	struct emusnd_stream *s = ss->runtime->private_data;

	switch (cmd) {
	case SNDRV_PCM_TRIGGER_START:
	case SNDRV_PCM_TRIGGER_RESUME:
		atomic_set(&s->running, 1);
		hrtimer_start(&s->timer, s->period_time, HRTIMER_MODE_REL);
		return 0;
	case SNDRV_PCM_TRIGGER_STOP:
	case SNDRV_PCM_TRIGGER_SUSPEND:
		/* the timer callback never takes the stream lock, so this is safe here */
		atomic_set(&s->running, 0);
		hrtimer_cancel(&s->timer);
		return 0;
	}
	return -EINVAL;
}

static snd_pcm_uframes_t emusnd_pcm_pointer(struct snd_pcm_substream *ss)
{
	struct emusnd_stream *s = ss->runtime->private_data;

	return s->pos;
}

static struct snd_pcm_ops emusnd_pcm_ops = {
	.open		= emusnd_pcm_open,
	.close		= emusnd_pcm_close,
	.ioctl		= snd_pcm_lib_ioctl,
	.hw_params	= emusnd_pcm_hw_params,
	.hw_free	= emusnd_pcm_hw_free,
	.prepare	= emusnd_pcm_prepare,
	.trigger	= emusnd_pcm_trigger,
	.pointer	= emusnd_pcm_pointer,
	.page		= snd_pcm_lib_get_vmalloc_page,
};

/* ---- /dev/emusnd_out --------------------------------------------------- */

static int emusnd_out_open(struct inode *inode, struct file *file)
{
	struct emusnd *chip = emusnd_chip;

	if (!chip)
		return -ENODEV;
	file->private_data = chip;
	mutex_lock(&chip->out_mutex);
	if (atomic_inc_return(&chip->out_readers) == 1)
		kfifo_reset_out(&chip->out_fifo);
	mutex_unlock(&chip->out_mutex);
	return nonseekable_open(inode, file);
}

static int emusnd_out_release(struct inode *inode, struct file *file)
{
	struct emusnd *chip = file->private_data;

	atomic_dec(&chip->out_readers);
	return 0;
}

static ssize_t emusnd_out_read(struct file *file, char __user *buf,
			       size_t count, loff_t *ppos)
{
	struct emusnd *chip = file->private_data;
	unsigned int copied = 0;
	int ret;

	for (;;) {
		mutex_lock(&chip->out_mutex);
		ret = kfifo_to_user(&chip->out_fifo, buf, count, &copied);
		mutex_unlock(&chip->out_mutex);
		if (ret)
			return ret;
		if (copied)
			return copied;
		if (file->f_flags & O_NONBLOCK)
			return -EAGAIN;
		ret = wait_event_interruptible(chip->out_wait,
					       !kfifo_is_empty(&chip->out_fifo));
		if (ret)
			return ret;
	}
}

static unsigned int emusnd_out_poll(struct file *file, poll_table *wait)
{
	struct emusnd *chip = file->private_data;

	poll_wait(file, &chip->out_wait, wait);
	return kfifo_is_empty(&chip->out_fifo) ? 0 : (POLLIN | POLLRDNORM);
}

static const struct file_operations emusnd_out_fops = {
	.owner		= THIS_MODULE,
	.open		= emusnd_out_open,
	.release	= emusnd_out_release,
	.read		= emusnd_out_read,
	.poll		= emusnd_out_poll,
	.llseek		= no_llseek,
};

static struct miscdevice emusnd_out_dev = {
	.minor	= MISC_DYNAMIC_MINOR,
	.name	= "emusnd_out",
	.fops	= &emusnd_out_fops,
};

/* ---- /dev/emusnd_in ---------------------------------------------------- */

static int emusnd_in_open(struct inode *inode, struct file *file)
{
	if (!emusnd_chip)
		return -ENODEV;
	file->private_data = emusnd_chip;
	return nonseekable_open(inode, file);
}

static ssize_t emusnd_in_write(struct file *file, const char __user *buf,
			       size_t count, loff_t *ppos)
{
	struct emusnd *chip = file->private_data;
	unsigned int copied = 0;
	int ret = 0;

	/*
	 * Never block: the host keeps sending microphone data whether or not
	 * anything records.  Whatever does not fit (no capture running, or
	 * the FIFO is full) is dropped.
	 */
	if (atomic_read(&chip->stream[SNDRV_PCM_STREAM_CAPTURE].running)) {
		mutex_lock(&chip->in_mutex);
		ret = kfifo_from_user(&chip->in_fifo, buf, count, &copied);
		mutex_unlock(&chip->in_mutex);
	}
	return ret ? ret : count;
}

static const struct file_operations emusnd_in_fops = {
	.owner		= THIS_MODULE,
	.open		= emusnd_in_open,
	.write		= emusnd_in_write,
	.llseek		= no_llseek,
};

static struct miscdevice emusnd_in_dev = {
	.minor	= MISC_DYNAMIC_MINOR,
	.name	= "emusnd_in",
	.fops	= &emusnd_in_fops,
};

/* ---- card -------------------------------------------------------------- */

static int emusnd_probe(struct platform_device *pdev)
{
	struct snd_card *card;
	struct snd_pcm *pcm;
	struct emusnd *chip;
	int i, err;

	err = snd_card_new(&pdev->dev, SNDRV_DEFAULT_IDX1, "emusnd", THIS_MODULE,
			   sizeof(*chip), &card);
	if (err < 0)
		return err;
	chip = card->private_data;
	chip->card = card;
	init_waitqueue_head(&chip->out_wait);
	mutex_init(&chip->out_mutex);
	mutex_init(&chip->in_mutex);
	atomic_set(&chip->out_readers, 0);
	for (i = 0; i < 2; i++) {
		struct emusnd_stream *s = &chip->stream[i];

		s->chip = chip;
		hrtimer_init(&s->timer, CLOCK_MONOTONIC, HRTIMER_MODE_REL);
		s->timer.function = emusnd_timer;
		tasklet_init(&s->tasklet, emusnd_tasklet, (unsigned long)s);
	}

	err = kfifo_alloc(&chip->out_fifo, EMUSND_FIFO_BYTES, GFP_KERNEL);
	if (err)
		goto err_card;
	err = kfifo_alloc(&chip->in_fifo, EMUSND_FIFO_BYTES, GFP_KERNEL);
	if (err)
		goto err_out_fifo;

	err = snd_pcm_new(card, "emusnd PCM", 0, 1, 1, &pcm);
	if (err < 0)
		goto err_in_fifo;
	pcm->private_data = chip;
	strlcpy(pcm->name, "emusnd PCM", sizeof(pcm->name));
	snd_pcm_set_ops(pcm, SNDRV_PCM_STREAM_PLAYBACK, &emusnd_pcm_ops);
	snd_pcm_set_ops(pcm, SNDRV_PCM_STREAM_CAPTURE, &emusnd_pcm_ops);

	strlcpy(card->driver, "emusnd", sizeof(card->driver));
	strlcpy(card->shortname, "emusnd", sizeof(card->shortname));
	strlcpy(card->longname, "Clova Desk emulator sound card", sizeof(card->longname));

	err = snd_card_register(card);
	if (err < 0)
		goto err_in_fifo;

	emusnd_chip = chip;
	err = misc_register(&emusnd_out_dev);
	if (err)
		goto err_chip;
	err = misc_register(&emusnd_in_dev);
	if (err)
		goto err_out_dev;

	platform_set_drvdata(pdev, card);
	dev_info(&pdev->dev, "emusnd: S16_LE %d Hz %d ch, /dev/emusnd_out, /dev/emusnd_in\n",
		 EMUSND_RATE, EMUSND_CHANNELS);
	return 0;

err_out_dev:
	misc_deregister(&emusnd_out_dev);
err_chip:
	emusnd_chip = NULL;
err_in_fifo:
	kfifo_free(&chip->in_fifo);
err_out_fifo:
	kfifo_free(&chip->out_fifo);
err_card:
	snd_card_free(card);
	return err;
}

static struct platform_driver emusnd_driver = {
	.probe	= emusnd_probe,
	.driver	= {
		.name	= "emusnd",
		.owner	= THIS_MODULE,
	},
};

static int __init emusnd_init(void)
{
	struct platform_device *pdev;
	int err;

	err = platform_driver_register(&emusnd_driver);
	if (err)
		return err;
	pdev = platform_device_register_simple("emusnd", -1, NULL, 0);
	if (IS_ERR(pdev)) {
		platform_driver_unregister(&emusnd_driver);
		return PTR_ERR(pdev);
	}
	return 0;
}
device_initcall(emusnd_init);

MODULE_DESCRIPTION("Clova Desk emulator sound card (PCM <-> character device pipe)");
MODULE_LICENSE("GPL v2");
