// Android's libcore creates dual-stack sockets even when DNS returns
// only A records. On this IPv4-only guest keep bionic's socket entry
// point and retry the Internet socket with AF_INET on EAFNOSUPPORT.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <sys/socket.h>

// Use bionic's accessor. The build uses musl headers only.
extern int *__errno(void);

int socket(int domain, int type, int protocol)
{
    int (*next)(int, int, int) = dlsym(RTLD_NEXT, "socket");
    if (!next) { *__errno() = ENOSYS; return -1; }
    int fd = next(domain, type, protocol);
    int kind = type & ~(SOCK_CLOEXEC | SOCK_NONBLOCK);
    if (fd == -1 && domain == AF_INET6 && *__errno() == EAFNOSUPPORT &&
        (kind == SOCK_STREAM || kind == SOCK_DGRAM))
        return next(AF_INET, type, protocol);
    return fd;
}
