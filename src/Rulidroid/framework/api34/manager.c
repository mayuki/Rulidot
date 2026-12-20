// Only the Wayland Canvas demo runs without an Android policy, since it
// shares a Debian VM. All API 34 base guest probes use the stock managers.
#include <string.h>
#include <sys/syscall.h>
#include <unistd.h>

int selinux_status_open(int fallback) { return 0; }
int selinux_status_updated(void) { return 0; }

int getcon(char **context)
{
    *context = strdup("u:r:servicemanager:s0");
    return *context ? 0 : -1;
}

int getpidcon(int pid, char **context)
{
    *context = strdup("u:r:shell:s0");
    return *context ? 0 : -1;
}

// API 34 asks for a security context on each inbound transaction. A kernel
// without Android policy cannot supply Android labels. Use the driver's
// original context-manager registration, as libbinder does on older kernels.
// The ioctl request numbers are the arm64 Linux Binder UAPI.
int ioctl(int fd, unsigned long request, void *arg)
{
    const unsigned long set_manager_ext = 0x4018620d;
    const unsigned long set_manager = 0x40046207;
    if (request == set_manager_ext) return syscall(__NR_ioctl, fd, set_manager, 0);
    return syscall(__NR_ioctl, fd, request, arg);
}
