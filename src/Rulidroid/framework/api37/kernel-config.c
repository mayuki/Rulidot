// Android 17 Debug reads the running kernel's config and aborts if it is
// unavailable. The shipped kernel omits IKCONFIG. Use its verified build
// configuration, compressed by the host and copied to guest tmpfs.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <string.h>
#include <stdint.h>
#include <stdbool.h>

void *gzopen(const char *path, const char *mode)
{
    void *(*next)(const char *, const char *) = dlsym(RTLD_NEXT, "gzopen");
    if (!next) return NULL;
    if (!strcmp(path, "/proc/config.gz") && mode[0] == 'r') path = "/run/android/config.gz";
    return next(path, mode);
}

// API 37 libmeminfo would abort opening a GPU accounting BPF map on
// this kernel. Report the metric as unavailable to its callers.
bool _ZN7android7meminfo21ReadProcessGpuUsageKbEjjPm(uint32_t pid, uint32_t gpu, uint64_t *kb)
{
    return false;
}
