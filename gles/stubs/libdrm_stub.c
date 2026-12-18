/*
 * libdrm replacement for the Clova Desk emulator: there is no DRM device, so
 * every call reports that.  See xf86drm.h.
 */
#include <errno.h>
#include <stdlib.h>
#include "xf86drm.h"

int drmIoctl(int fd, unsigned long request, void *arg) { errno = ENODEV; return -1; }
drmVersionPtr drmGetVersion(int fd) { return NULL; }
void drmFreeVersion(drmVersionPtr v) { }
int drmGetCap(int fd, uint64_t capability, uint64_t *value) { return -ENODEV; }
int drmGetDevices2(uint32_t flags, drmDevicePtr devices[], int max_devices) { return 0; }
int drmGetDevices(drmDevicePtr devices[], int max_devices) { return 0; }
void drmFreeDevices(drmDevicePtr devices[], int count) { }
int drmGetDevice2(int fd, uint32_t flags, drmDevicePtr *device) { return -ENODEV; }
int drmGetDevice(int fd, drmDevicePtr *device) { return -ENODEV; }
void drmFreeDevice(drmDevicePtr *device) { }
char *drmGetDeviceNameFromFd2(int fd) { return NULL; }
char *drmGetDeviceNameFromFd(int fd) { return NULL; }
int drmGetNodeTypeFromFd(int fd) { return -1; }
int drmPrimeHandleToFD(int fd, uint32_t handle, uint32_t flags, int *prime_fd) { return -ENODEV; }
int drmPrimeFDToHandle(int fd, int prime_fd, uint32_t *handle) { return -ENODEV; }
int drmCloseBufferHandle(int fd, uint32_t handle) { return -ENODEV; }
int drmSyncobjCreate(int fd, uint32_t flags, uint32_t *handle) { return -ENODEV; }
int drmSyncobjDestroy(int fd, uint32_t handle) { return -ENODEV; }
int drmSyncobjImportSyncFile(int fd, uint32_t handle, int sync_file_fd) { return -ENODEV; }
int drmSyncobjExportSyncFile(int fd, uint32_t handle, int *sync_file_fd) { return -ENODEV; }
int drmSyncobjWait(int fd, uint32_t *handles, unsigned n, int64_t t, unsigned f, uint32_t *first) { return -ENODEV; }
int drmSyncobjFDToHandle(int fd, int obj_fd, uint32_t *handle) { return -ENODEV; }
int drmSyncobjHandleToFD(int fd, uint32_t handle, int *obj_fd) { return -ENODEV; }
int drmDevicesEqual(drmDevicePtr a, drmDevicePtr b) { return a == b; }
char *drmGetRenderDeviceNameFromFd(int fd) { return NULL; }
int drmCommandNone(int fd, unsigned long i) { return -ENODEV; }
int drmCommandRead(int fd, unsigned long i, void *data, unsigned long size) { return -ENODEV; }
int drmCommandWrite(int fd, unsigned long i, void *data, unsigned long size) { return -ENODEV; }
int drmCommandWriteRead(int fd, unsigned long i, void *data, unsigned long size) { return -ENODEV; }
