// Init normally opens these sockets before exec. Run a single primary
// Zygote and check the real command protocol, entirely inside the base guest.
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <fcntl.h>
#include <grp.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

static int inherited_socket(const char *name, int type)
{
    char env[64], value[16];
    struct sockaddr_un addr = { .sun_family = AF_UNIX };
    snprintf(addr.sun_path, sizeof(addr.sun_path), "/dev/socket/%s", name);
    // Match init. Both root and system_server (GID 1000) are clients.
    int fd = socket(AF_UNIX, type, 0);
    int pass = 1;
    // Only lmkd requests credentials. zygote_next and traced call listen().
    int lmkd = !strcmp(name, "lmkd");
    int traced = !strcmp(name, "traced_consumer") || !strcmp(name, "traced_producer");
    if (fd < 0 || (lmkd && setsockopt(fd, SOL_SOCKET, SO_PASSCRED, &pass, sizeof(pass))) ||
        bind(fd, (void *)&addr, sizeof(addr)) ||
        chown(addr.sun_path, lmkd ? 1000 : 0, traced ? 0 : 1000) ||
        chmod(addr.sun_path, traced ? 0666 : 0660) ||
        (!traced && strcmp(name, "zygote_next") && listen(fd, 8))) {
        perror(name);
        exit(1);
    }
    snprintf(env, sizeof(env), "ANDROID_SOCKET_%s", name);
    snprintf(value, sizeof(value), "%d", fd);
    if (setenv(env, value, 1)) exit(1);
    return fd;
}

static int query(int fd, const char *command, const char *expected)
{
    uint32_t length;
    char response[64];
    if (dprintf(fd, "1\n%s\n", command) < 0 ||
        recv(fd, &length, sizeof(length), MSG_WAITALL) != sizeof(length)) return -1;
    length = ntohl(length);
    if (length != strlen(expected) || length > sizeof(response) ||
        recv(fd, response, length, MSG_WAITALL) != length) return -1;
    return memcmp(response, expected, length);
}

int main(int argc, char **argv)
{
#ifdef RULIDROID_API37
    // Traceur queries the SDK's Perfetto service when Developer options
    // is disabled. Match the socket modes and nobody identity in perfetto.rc.
    if (argc == 2 && !strcmp(argv[1], "--traced")) {
        inherited_socket("traced_consumer", SOCK_STREAM);
        inherited_socket("traced_producer", SOCK_STREAM);
        if (setgroups(0, NULL) || setgid(9999) || setuid(9999)) return 1;
        execl("/system/bin/traced", "traced", (char *)NULL);
        perror("traced");
        return 1;
    }
    // Mirror the init service for Android 17 native isolated processes.
    if (argc == 2 && !strcmp(argv[1], "--native")) {
        // Let liblog take the lowest free descriptor on exec. Otherwise
        // it reuses the closed listener in the child and fails the FD audit.
        if (open("/dev/null", O_RDONLY | O_CLOEXEC) < 0) {
            perror("reserve native Zygote log descriptor");
            return 1;
        }
        inherited_socket("zygote_next", SOCK_SEQPACKET);
        execl("/system/bin/zygote_next", "zygote_next", "--name", "zygote_next",
              "--species", "android-native-app", "--log-level", "INFO",
              "--arg-buf-padding", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", (char *)NULL);
        perror("zygote_next");
        return 1;
    }
#endif
    if (argc == 2 && !strcmp(argv[1], "--lmkd")) {
        inherited_socket("lmkd", SOCK_SEQPACKET);
        execl("/system/bin/lmkd", "lmkd", (char *)NULL);
        perror("lmkd");
        return 1;
    }
    int apps = argc == 2 && !strcmp(argv[1], "--apps");
    int system_server = apps || (argc == 2 && !strcmp(argv[1], "--system-server"));
    const char *script = getenv("RULIDOT_CHECK_SERVICES");
    if (system_server && (!script || script[0] != '/')) {
        fputs("Missing guest service check script\n", stderr);
        return 1;
    }
    // Android 17 registers Perfetto JNI during full preload.
#ifdef RULIDROID_API37
    if (system_server) apps = 1;
#endif
    int server = inherited_socket("zygote", SOCK_STREAM);
    int pool = inherited_socket("usap_pool_primary", SOCK_STREAM);
    pid_t child = fork();
    if (child < 0) return 1;
    if (child == 0) {
        // Keep the guest probe outside the Zygote group so we can stop
        // the server and its parent before the property service exits.
        if (setpgid(0, 0)) { perror("Zygote process group"); _exit(1); }
        // Android init starts Zygote without the CLI's pipes. With full
        // preloading the runtime retains a duplicate of a standard stream,
        // and its descriptor check rejects FIFOs before the first fork.
        if (apps && (!freopen("/dev/null", "r", stdin) ||
                     !freopen("/dev/null", "w", stdout) ||
                     !freopen("/dev/null", "w", stderr))) _exit(1);
        unsetenv("CLASSPATH");
#ifdef RULIDROID_API37
        // Apps such as Traceur use the Android shell and tools by name.
        if (apps && setenv("PATH", "/system/bin:/system/xbin:/vendor/bin:/apex/com.android.art/bin", 1)) _exit(1);
#endif
        execl("/system/bin/app_process64", "app_process64", "-Xzygote", "-Xnorelocate",
              "-Ximage:/system/framework/boot.art", "-Xnoimage-dex2oat",
              "/system/bin", "--zygote", system_server ? "--start-system-server" : "--enable-lazy-preload",
              system_server && !apps ? "--enable-lazy-preload" : NULL, (char *)NULL);
        perror("exec Zygote");
        _exit(1);
    }
    close(server);
    close(pool);
    signal(SIGPIPE, SIG_IGN);
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    struct sockaddr_un addr = { AF_UNIX, "/dev/socket/zygote" };
    struct timeval timeout = { .tv_sec = 60 };
    char pid[24];
    snprintf(pid, sizeof(pid), "%d", child);
    // API 37 authenticates the system UID on the Zygote socket. Use
    // the system client credentials just for connect, before launching
    // the privileged service checks.
    int ok = fd >= 0 && !setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout))
#ifdef RULIDROID_API37
        && !setegid(1000) && !seteuid(1000)
#endif
        && !connect(fd, (void *)&addr, sizeof(addr))
#ifdef RULIDROID_API37
        && !seteuid(0) && !setegid(0)
#endif
        && !query(fd, "--query-abi-list", "arm64-v8a")
        && !query(fd, "--get-pid", pid);
    close(fd);
    if (ok) {
        printf("Zygote socket OK: pid=%s abi=arm64-v8a\n", pid);
        fflush(stdout);
    }
    if (ok && system_server) {
        pid_t check = fork();
        if (check == 0) {
            signal(SIGPIPE, SIG_DFL);
            execl("/bin/sh", "sh", script, pid, (char *)NULL);
            _exit(1);
        }
        int status;
        ok = check > 0 && waitpid(check, &status, 0) == check &&
             WIFEXITED(status) && WEXITSTATUS(status) == 0;
    }
    kill(-child, SIGKILL);
    waitpid(child, NULL, 0);
    if (!ok) {
        fputs("Android startup probe failed\n", stderr);
        return 1;
    }
    return 0;
}
