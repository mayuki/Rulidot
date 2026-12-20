// API 34 libcutils uses memfd via sys.use_memfd=true in the Rulidot guest.
// Add the fixed-size property required by Chromium only for its named
// shared memory regions (base/android/linker/ashmem.cc, IsMemfdFd).
// Preserve bionic's write seals and all checks.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <string.h>
#include <unistd.h>

extern int *__errno(void);  // bionic accessor, musl headers only

int ashmem_create_region(const char *name, size_t size)
{
    int (*create_region)(const char *, size_t) = dlsym(RTLD_NEXT, "ashmem_create_region");
    if (!create_region) { *__errno() = ENOSYS; return -1; }
    int fd = create_region(name, size);
    static const char prefix[] = "shared_memory/";
    if (fd < 0 || !name || strncmp(name, prefix, sizeof(prefix) - 1) != 0)
        return fd;

    if (fcntl(fd, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK) < 0) {
        int error = *__errno();
        close(fd);
        *__errno() = error;
        return -1;
    }
    return fd;
}
