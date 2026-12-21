// Supply the descriptors that Android init normally passes to the SDK's
// logd and adbd. The two services keep their original Android protocols.
#define _GNU_SOURCE
#include <errno.h>
#include <grp.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

// API 34 adbd consults fs_config when pushing to a path outside /data.
// Only the legacy shell-only /sdcard symlink needs an ownership override.
// Supply shell-owned entries only to this daemon in its own mount namespace.
static int storage_config(const char *name, int mode)
{
    char path[64], overlay[64];
    snprintf(path, sizeof(path), "/system/etc/%s", name);
    snprintf(overlay, sizeof(overlay), "/run/android/adb/%s", name);
    struct stat st;
    if (stat(path, &st)) return -1;
    if (st.st_size != 0) {
        errno = EEXIST;
        return -1;
    }
    FILE *out = fopen(overlay, "wb");
    if (!out) return -1;
    // Little-endian fs_path_config_from_file records, padded to 8 bytes.
    struct entry {
        uint16_t length, mode, uid, gid;
        uint64_t capabilities;
        char prefix[32];
    } entries[] = {
        {sizeof(struct entry), mode, 2000, 2000, 0, "sdcard/*"},
        {sizeof(struct entry), mode, 2000, 2000, 0, "storage/self/primary/*"},
        {sizeof(struct entry), mode, 2000, 2000, 0, "storage/emulated/0/*"},
    };
    size_t written = fwrite(entries, sizeof(entries), 1, out);
    if (fclose(out) || written != 1) return -1;
    return mount(overlay, path, NULL, MS_BIND, NULL);
}

static void inherit(const char *name, int type, int uid, int gid, int mode)
{
    struct sockaddr_un addr = {.sun_family = AF_UNIX};
    char key[64], value[16];
    snprintf(addr.sun_path, sizeof(addr.sun_path), "/dev/socket/%s", name);
    int fd = socket(AF_UNIX, type, 0), pass = 1;
    if (fd < 0 || (type == SOCK_DGRAM && setsockopt(fd, SOL_SOCKET, SO_PASSCRED, &pass, sizeof(pass))) ||
        bind(fd, (void *)&addr, sizeof(addr)) || chown(addr.sun_path, uid, gid) ||
        chmod(addr.sun_path, mode)) {
        perror(name);
        exit(1);
    }
    snprintf(key, sizeof(key), "ANDROID_SOCKET_%s", name);
    snprintf(value, sizeof(value), "%d", fd);
    if (setenv(key, value, 1)) exit(1);
}

int main(int argc, char **argv)
{
    if (argc != 2) return 2;
    if (!strcmp(argv[1], "adbd")) {
        struct stat storage;
        if (unshare(CLONE_NEWNS) || mount(NULL, "/", NULL, MS_PRIVATE | MS_REC, NULL) ||
            lstat("/storage/emulated/0", &storage) ||
            (S_ISLNK(storage.st_mode) &&
             (storage_config("fs_config_files", 0600) || storage_config("fs_config_dirs", 0700)))) {
            perror("adb storage");
            return 1;
        }
        inherit("adbd", SOCK_SEQPACKET, 1000, 1000, 0660);
        execl("/apex/com.android.adbd/bin/adbd", "adbd", (char *)NULL);
    } else if (!strcmp(argv[1], "logd")) {
        const int logd = 1036;
        inherit("logd", SOCK_STREAM, logd, logd, 0666);
        inherit("logdr", SOCK_SEQPACKET, logd, logd, 0666);
        inherit("logdw", SOCK_DGRAM, logd, logd, 0222);
        gid_t groups[] = {1000, 1032, 3009};
        if (setgroups(3, groups) || setgid(logd) || setuid(logd)) {
            perror("logd uid");
            return 1;
        }
        execl("/system/bin/logd", "logd", (char *)NULL);
    } else return 2;
    perror(argv[1]);
    return 1;
}
