// Exercise path selection on the host without touching a real /data tree.
#define _GNU_SOURCE
#include <assert.h>
#include <errno.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

static const char ce[] = "/data/data/com.android.devicelock";
static const char de[] = "/data/user_de/0/com.android.devicelock";
static const char marker[] = "/run/android/installd/com.android.devicelock";
static const char *existing;
static int lookup_error = ENOENT;
static char actual[512];

static int lookup(const char *path, struct stat *st)
{
    if (!strcmp(path, marker)) {
        st->st_mode = S_IFREG;
        return 0;
    }
    if (existing && !strcmp(path, existing)) {
        st->st_mode = S_IFLNK;
        return 0;
    }
    errno = lookup_error;
    return -1;
}

static int record_path(const char *path)
{
    assert(strlen(path) < sizeof(actual));
    strcpy(actual, path);
    return 0;
}

int *__errno(void) { return &errno; }
#define lstat lookup
#define syscall(number, path, ...) record_path(path)
#include "../installd-storage.c"

int main(void)
{
    const char *key = "user.default";
    setxattr(ce, key, NULL, 0, 0);
    assert(!strcmp(actual, marker));
    getxattr(ce, key, NULL, 0);
    assert(!strcmp(actual, marker));

    const char *other[] = {de, "/data/data/com.android.devicelockcontroller",
        "/data/user/1/com.android.devicelock", "/data/data/com.android.devicelock/../other",
        "/data/data/org.rulidot.counter"};
    for (size_t i = 0; i < sizeof(other) / sizeof(*other); i++) {
        getxattr(other[i], key, NULL, 0);
        assert(!strcmp(actual, other[i]));
    }
    setxattr(ce, "security.selinux", NULL, 0, 0);
    assert(!strcmp(actual, ce));
    setxattr(ce, key, "x", 1, 0);
    assert(!strcmp(actual, ce));
    setxattr(ce, key, NULL, 0, 1);
    assert(!strcmp(actual, ce));
    existing = ce;
    getxattr(ce, key, NULL, 0);
    assert(!strcmp(actual, ce));
    existing = de;
    getxattr(ce, key, NULL, 0);
    assert(!strcmp(actual, ce));
    existing = NULL;
    lookup_error = EACCES;
    getxattr(ce, key, NULL, 0);
    assert(!strcmp(actual, ce));
    puts("installd storage marker checks passed");
}
