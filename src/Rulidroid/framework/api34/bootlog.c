// Small logdw receiver for the isolated guest. Keep only startup
// messages. Android's logger_entry write header is packed: id, tid, sec,
// nsec (11 bytes), followed by priority and two NUL-terminated strings.
#define _GNU_SOURCE
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

static int interesting(const char *tag, const char *msg)
{
    if (!strcmp(tag, "RulidroidGL")) return 1;
    if (!strcmp(tag, "RulidroidBench")) return !strncmp(msg, "canvas-benchmark ", 17);
    if (!strcmp(tag, "RulidroidCanvas")) return !strcmp(msg, "Using host GPU coverage");
    if (!strcmp(tag, "RulidotHttps") || !strcmp(tag, "RulidotWebView")) return 1;
    if (!strcmp(tag, "chromium") && strstr(msg, "Failed to create android native fence sync object"))
        return 1;
    // Keep the process identity line for native crashes during APK startup.
    if (!strcmp(tag, "DEBUG"))
        return strstr(msg, ">>> org.rulidot.") || strstr(msg, ">>> org.chromium.chrome <<<");
    if (!strcmp(tag, "SystemServerTiming"))
        return (!strncmp(msg, "OnBootPhase_", 12) && !strchr(msg + 12, '_')) ||
               !strncmp(msg, "startHomeOnAllDisplays", 22) ||
               !strncmp(msg, "LockSettingsThirdPartyAppsStarted", 32);
    if (!strcmp(tag, "SystemServiceManager")) return !strcmp(msg, "Starting phase 1000");
    if (!strcmp(tag, "SurfaceFlinger")) return !strncmp(msg, "Boot is finished", 16);
    if (!strcmp(tag, "vold")) return !strncmp(msg, "Failed to prepare /data/", 24);
    if (!strcmp(tag, "ActivityManager"))
        return !strncmp(msg, "Start proc ", 11) || !strncmp(msg, "ANR in ", 7) ||
               !strncmp(msg, "User 0 state changed", 20) ||
               !strncmp(msg, "Unlocking user 0 progress", 25) ||
               !strncmp(msg, "Process com.android.", 20);
    if (!strcmp(tag, "ActivityTaskManager"))
        return !strncmp(msg, "START ", 6) || !strncmp(msg, "Displayed ", 10);
    if (!strcmp(tag, "ArtService") && strstr(msg, "packageName = org.rulidot.counter"))
        return 1;
    if (!strcmp(tag, "PackageManager"))
        return strstr(msg, "Failed to rename") || strstr(msg, "Failed to restorecon") ||
               strstr(msg, "Failed to migrate ");
    if (!strcmp(tag, "DeviceLockServiceImpl")) return strstr(msg, "User unlocked reported for: UserHandle{0}") != NULL;
    if (!strcmp(tag, "DeviceLockControllerApplication")) return !strcmp(msg, "Policies enforced") || !strcmp(msg, "onCreate");
    if (!strcmp(tag, "PowerManagerService"))
        return strstr(msg, "sleep") || strstr(msg, "Waking up");
    if (!strcmp(tag, "WindowManager"))
        return !strncmp(msg, "Displayed ", 10) || !strncmp(msg, "Not going home", 14);
    if (!strcmp(tag, "Zygote")) return !strncmp(msg, "Forked child", 12) || strstr(msg, "preloaded ");
    return (!strcmp(tag, "AndroidRuntime") && strstr(msg, "FATAL EXCEPTION")) ||
           strstr(msg, "JNI FatalError") ||
           strstr(msg, "Fatal signal") || strstr(msg, "WATCHDOG KILLING") ||
           strstr(msg, "Successfully registered Keystore") ||
           strstr(msg, "Failure starting system services");
}

int main(int argc, char **argv)
{
    // With adbd enabled the SDK's logd owns logdw. Subscribe to the
    // same three text buffers via logdr, including already queued events.
    int reader = argc == 2 && !strcmp(argv[1], "--reader");
    struct sockaddr_un addr = { .sun_family = AF_UNIX, .sun_path = "/dev/socket/logdw" };
    int fd = socket(AF_UNIX, (reader ? SOCK_SEQPACKET : SOCK_DGRAM) | SOCK_CLOEXEC, 0);
    if (reader) {
        const char command[] = "stream lids=0,3,4";
        strcpy(addr.sun_path, "/dev/socket/logdr");
        if (fd < 0 || connect(fd, (void *)&addr, sizeof(addr)) ||
            write(fd, command, sizeof(command) - 1) != sizeof(command) - 1) {
            perror("logdr");
            return 1;
        }
    } else if (fd < 0 || bind(fd, (void *)&addr, sizeof(addr)) || chmod(addr.sun_path, 0666)) {
        perror("logdw");
        return 1;
    }
    setvbuf(stdout, NULL, _IOLBF, 0);
    for (;;) {
        char buf[8192];
        ssize_t n = read(fd, buf, sizeof(buf));
        if (n < 0 && errno == EINTR) continue;
        if (n < 0 || (reader && n == 0)) return 1;
        if (n < 15) continue;
        uint16_t header = 11;
        if (reader) {
            // logger_entry v4 carries its own little-endian hdr_size.
            if (n < 28) continue;
            memcpy(&header, buf + 2, sizeof(header));
            if (header < 28) continue;
        } else if (buf[0] != 0 && buf[0] != 3 && buf[0] != 4) continue;
        if (n < header + 4) continue;
        const char *tag = buf + header + 1;
        const char *end = memchr(tag, 0, buf + n - tag);
        if (!end || end + 1 >= buf + n) continue;
        const char *msg = end + 1;
        if (!memchr(msg, 0, buf + n - msg) || !interesting(tag, msg)) continue;
        // The desktop stops reading when it sees a fatal system_server
        // header. Preserve the exception and stack in the host log first.
        if (!strcmp(tag, "AndroidRuntime") && strstr(msg, "FATAL EXCEPTION IN SYSTEM PROCESS")) {
            const char *cause = strchr(msg, '\n');
            if (cause) {
                printf("AndroidRuntime %.4096s\n", cause + 1);
                printf("%s %.*s\n", tag, (int)(cause - msg), msg);
                continue;
            }
        }
        printf("%s %.1024s\n", tag, msg);
    }
}
