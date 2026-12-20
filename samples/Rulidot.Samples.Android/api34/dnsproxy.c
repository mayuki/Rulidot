// Minimal dnsproxyd getaddrinfo protocol for API 34 bionic. This helper
// links static musl so its own lookups go to the VM's /etc/resolv.conf.
#include <arpa/inet.h>
#include <errno.h>
#include <grp.h>
#include <netdb.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/un.h>
#include <unistd.h>

static int word(FILE *out, int value)
{
    uint32_t n = htonl(value);
    return fwrite(&n, sizeof(n), 1, out) == 1;
}

static void resolve(FILE *client)
{
    char request[512], host[256], service[32];
    size_t n = 0;
    for (;;) {
        int c = fgetc(client);
        if (c == EOF || n == sizeof(request)) return;
        request[n++] = c;
        if (c == 0) break;
    }

    int flags, family, type, protocol;
    unsigned netid;
    struct addrinfo *list = NULL;
    if (sscanf(request, "getaddrinfo %255s %31s %d %d %d %d %u",
               host, service, &flags, &family, &type, &protocol, &netid) != 7 ||
            (family != -1 && family != AF_UNSPEC && family != AF_INET) ||
            (type > 0 && type != SOCK_STREAM && type != SOCK_DGRAM)) goto error;
    struct addrinfo hints = {
        .ai_family = AF_INET,
        .ai_socktype = type < 0 ? 0 : type,
        .ai_protocol = protocol < 0 ? 0 : protocol
    };
    if (getaddrinfo(host, !strcmp(service, "^") ? NULL : service, &hints, &list)) goto error;
    fwrite("222", 1, 4, client);
    for (struct addrinfo *ai = list; ai; ai = ai->ai_next) {
        if (!word(client, 1) || !word(client, 0) || !word(client, AF_INET) ||
            !word(client, ai->ai_socktype) || !word(client, ai->ai_protocol) ||
            !word(client, ai->ai_addrlen) ||
            fwrite(ai->ai_addr, ai->ai_addrlen, 1, client) != 1 || !word(client, 0)) break;
    }
    word(client, 0);
    freeaddrinfo(list);
    return;
error:
    fwrite("401", 1, 4, client);
    word(client, 7); // bionic EAI_NODATA
}

int main(void)
{
    struct sockaddr_un addr = { .sun_family = AF_UNIX, .sun_path = "/dev/socket/dnsproxyd" };
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0 || bind(fd, (void *)&addr, sizeof(addr)) ||
        chown(addr.sun_path, 0, 3003) || chmod(addr.sun_path, 0660) || listen(fd, 8)) {
        perror("dnsproxyd");
        return 1;
    }
    // Access to the socket requires Android's INTERNET group. The resolver
    // does not need root once the socket has been created.
    if (setgroups(0, NULL) || setgid(3003) || setuid(65534)) {
        perror("dnsproxyd credentials");
        return 1;
    }
    signal(SIGPIPE, SIG_IGN);
    for (;;) {
        int sock = accept(fd, NULL, NULL);
        if (sock < 0 && errno == EINTR) continue;
        if (sock < 0) return 1;
        struct timeval timeout = { .tv_sec = 3 };
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
        FILE *client = fdopen(sock, "r+");
        if (!client) { close(sock); continue; }
        resolve(client);
        fclose(client);
    }
}
