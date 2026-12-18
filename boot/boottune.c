/*
 * Shortens a pointless wait while Android boots (service emu-boottune in init.emu.rc).
 *
 * WindowManager turns the screen on once the wallpaper has been drawn.  The Clova Desk has no SystemUI
 * package and therefore no wallpaper component, so this never happens and the boot always runs into
 * WindowManager's 30 s fallback ("BOOT TIMEOUT: forcing display enabled").  This program waits for
 * system_server and lowers that one constant in its memory:
 *
 *     mH.sendEmptyMessageDelayed(H.BOOT_TIMEOUT, 30 * 1000)   ->   mov x3, #30000 ; mov w2, #23
 *
 * Only the private copy in the process changes, neither the system partition nor the compiled code in
 * /data.  Nothing is written unless the code is found exactly once.
 *
 *   boottune <milliseconds>
 */
#include <ctype.h>
#include <dirent.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#define MOV_X3(n)   (0xd2800003u | (uint32_t)(n) << 5)
#define MOV_W2_23   0x528002e2u

static void klog(const char *fmt, ...)
{
    char b[160];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    FILE *f = fopen("/dev/kmsg", "w");
    if (f) {
        fprintf(f, "emu: boottune: %s\n", b);
        fclose(f);
    }
}

static int find_system_server(void)
{
    DIR *d = opendir("/proc");
    struct dirent *e;
    int pid = 0;
    while (d && !pid && (e = readdir(d))) {
        char p[64], name[32] = "";
        if (!isdigit((unsigned char)e->d_name[0]))
            continue;
        snprintf(p, sizeof p, "/proc/%.20s/cmdline", e->d_name);
        int fd = open(p, O_RDONLY);
        if (fd < 0)
            continue;
        ssize_t n = read(fd, name, sizeof name - 1);
        close(fd);
        if (n > 0 && !strcmp(name, "system_server"))
            pid = atoi(e->d_name);
    }
    if (d)
        closedir(d);
    return pid;
}

static int find_code(int pid, uint64_t *start, uint64_t *end)
{
    char p[64], line[512];
    int found = 0;
    snprintf(p, sizeof p, "/proc/%d/maps", pid);
    FILE *f = fopen(p, "r");
    while (f && !found && fgets(line, sizeof line, f)) {
        unsigned long long a, b;
        char perm[8];
        if (sscanf(line, "%llx-%llx %7s", &a, &b, perm) == 3 && !strcmp(perm, "r-xp") &&
            (strstr(line, "services.jar@classes.dex") || strstr(line, "/services.odex"))) {
            *start = a;
            *end = b;
            found = 1;
        }
    }
    if (f)
        fclose(f);
    return found;
}

int main(int argc, char **argv)
{
    int ms = argc > 1 ? atoi(argv[1]) : 0, pid = 0, matches = 0;
    uint64_t start = 0, end = 0, at = 0;
    char p[64];

    if (ms < 1 || ms > 30000)
        return 1;
    for (int i = 0; i < 3000; i++) {            /* system_server starts within minutes */
        if ((pid = find_system_server()) && find_code(pid, &start, &end))
            break;
        pid = 0;
        usleep(200000);
    }
    if (!pid) {
        klog("system_server not found");
        return 1;
    }
    snprintf(p, sizeof p, "/proc/%d/mem", pid);
    int fd = open(p, O_RDWR);
    size_t len = end - start;
    uint32_t *code = malloc(len);
    size_t got = 0;
    while (fd >= 0 && code && got < len) {
        ssize_t n = pread64(fd, (char *)code + got, len - got, start + got);
        if (n <= 0)
            break;
        got += n;
    }
    for (size_t i = 0; i + 1 < got / 4; i++)
        if (code[i] == MOV_X3(30000) && code[i + 1] == MOV_W2_23) {
            at = start + i * 4;
            matches++;
        }
    if (matches != 1) {
        klog("boot timeout not changed (%d matches in %zu of %zu bytes)", matches, got, len);
        return 1;
    }
    uint32_t insn = MOV_X3(ms);
    if (pwrite64(fd, &insn, 4, at) != 4) {
        klog("cannot write to system_server");
        return 1;
    }
    klog("WindowManager boot timeout 30000 -> %d ms", ms);
    return 0;
}
