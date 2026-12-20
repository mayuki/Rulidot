// API 34 installd migrates every system package on an unencrypted volume.
// PackageManager forbids app storage for APEX containers and the SDK sandbox.
// Store their empty default-storage xattr in per-boot tmpfs instead. Only
// installd loads this helper. All actual app data stays on its original inode.
#define _GNU_SOURCE
#include <errno.h>
#include <limits.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

extern int *__errno(void); // bionic accessor, musl headers only

static const char markers[] = "/run/android/installd/";
static const char de_prefix[] = "/data/user_de/0/";
#define MARKER_SIZE (sizeof(markers) + NAME_MAX)

static const char *storage_path(const char *path, const char *key, char *marker)
{
    static const char ce[] = "/data/data/";
    static const char prefix[] = "com.android.";
    if (strcmp(key, "user.default") || strncmp(path, ce, sizeof(ce) - 1)) return path;
    const char *name = path + sizeof(ce) - 1;
    if (strncmp(name, prefix, sizeof(prefix) - 1) || strchr(name, '/') || strlen(name) > NAME_MAX)
        return path;

    // The boot script creates one marker per verified package. Never divert
    // an xattr for an existing CE or DE tree (including dangling symlinks).
    snprintf(marker, MARKER_SIZE, "%s%s", markers, name);
    struct stat st;
    if (lstat(marker, &st) || !S_ISREG(st.st_mode)) return path;
    if (!lstat(path, &st) || *__errno() != ENOENT) return path;
    char de[sizeof(de_prefix) + NAME_MAX];
    snprintf(de, sizeof(de), "%s%s", de_prefix, name);
    if (!lstat(de, &st) || *__errno() != ENOENT) return path;
    return marker;
}

ssize_t getxattr(const char *path, const char *key, void *value, size_t size)
{
    char marker[MARKER_SIZE];
    if (!value && !size) path = storage_path(path, key, marker);
    return syscall(SYS_getxattr, path, key, value, size);
}

int setxattr(const char *path, const char *key, const void *value, size_t size, int flags)
{
    char marker[MARKER_SIZE];
    if (!value && !size && !flags) path = storage_path(path, key, marker);
    return syscall(SYS_setxattr, path, key, value, size, flags);
}
