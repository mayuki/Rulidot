// Android's libcore creates dual-stack sockets even when DNS returns
// only A records. On this IPv4-only guest keep bionic's socket entry
// point and retry the Internet socket with AF_INET on EAFNOSUPPORT.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <netinet/in.h>
#include <string.h>
#include <sys/socket.h>

// Use bionic's accessor. The build uses musl headers only.
extern int *__errno(void);
extern const char *getprogname(void);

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

static int ipv4_socket(int fd)
{
    int family;
    socklen_t size = sizeof(family);
    return !getsockopt(fd, SOL_SOCKET, SO_DOMAIN, &family, &size) && family == AF_INET;
}

int setsockopt(int fd, int level, int name, const void *value, socklen_t size)
{
    int (*next)(int, int, int, const void *, socklen_t) = dlsym(RTLD_NEXT, "setsockopt");
    if (!next) { *__errno() = ENOSYS; return -1; }
    if (level == IPPROTO_IPV6 && name == IPV6_V6ONLY && value && size == sizeof(int) &&
        !*(const int *)value && ipv4_socket(fd)) return 0;
    return next(fd, level, name, value, size);
}

// DatagramSocket and adbd can still pass a dual-stack bind address after
// falling back to IPv4. Leave real IPv6 sockets and other families alone.
int bind(int fd, const struct sockaddr *addr, socklen_t size)
{
    int (*next)(int, const struct sockaddr *, socklen_t) = dlsym(RTLD_NEXT, "bind");
    if (!next) { *__errno() = ENOSYS; return -1; }
    if (addr && size >= sizeof(struct sockaddr_in6) && addr->sa_family == AF_INET6 && ipv4_socket(fd)) {
        const struct sockaddr_in6 *v6 = (const void *)addr;
        struct sockaddr_in local = { .sin_family = AF_INET, .sin_port = v6->sin6_port };
        if (IN6_IS_ADDR_LOOPBACK(&v6->sin6_addr))
            local.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        else if (IN6_IS_ADDR_UNSPECIFIED(&v6->sin6_addr)) {
            // Keep reverse TCP listeners local to the guest.
            if (!strcmp(getprogname(), "adbd")) local.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        } else if (IN6_IS_ADDR_V4MAPPED(&v6->sin6_addr))
            memcpy(&local.sin_addr, &v6->sin6_addr.s6_addr[12], sizeof(local.sin_addr));
        else
            return next(fd, addr, size);
        return next(fd, (const void *)&local, sizeof(local));
    }
    return next(fd, addr, size);
}
