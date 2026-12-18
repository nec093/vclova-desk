/*
 * Replacement for libdrm's <libsync.h> (sync file helpers), used only by Mesa's
 * self tests here.  The emulator's kernel has no sync file support.
 */
#ifndef LIBSYNC_STUB_H
#define LIBSYNC_STUB_H
static inline int sync_wait(int fd, int timeout) { return -1; }
static inline int sync_merge(const char *name, int fd1, int fd2) { return -1; }
#endif
