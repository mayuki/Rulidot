// Single writer for the legacy flat bionic property area used by this guest.
// The image's own libc maps the file read-only. No property persistence.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <spawn.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

typedef _Atomic uint32_t word;
struct node {
    uint32_t length;
    word property, left, right, children;
    char name[];
};
struct property {
    word serial;
    char value[92], name[];
};
struct property_area {
    uint32_t used;
    word serial;
    uint32_t magic, version, reserved[28];
    char data[131072 - 128];
};
_Static_assert(sizeof(struct property_area) == 131072 && sizeof(struct node) == 20 &&
               sizeof(struct property) == 96, "arm64 bionic property layout");

static struct property_area *area;

static uint32_t allocate(size_t bytes)
{
    uint32_t offset = area->used;
    size_t size = (bytes + 3) & ~(size_t)3;
    if (size > sizeof(area->data) - offset) return 0;
    area->used += size;
    return offset;
}

static void wake(word *address)
{
    syscall(SYS_futex, address, 1 /* FUTEX_WAKE, shared */, INT_MAX, NULL, NULL, 0);
}

static void update(struct property *prop, const char *value)
{
    // Match bionic's SystemProperties::Update. Readers seeing the dirty bit
    // use the backup immediately after the trie root until the new serial.
    uint32_t dirty = atomic_load(&prop->serial) | 1u;
    memcpy(area->data + sizeof(struct node), prop->value, sizeof(prop->value));
    atomic_store(&prop->serial, dirty);
    atomic_thread_fence(memory_order_release);
    strcpy(prop->value, value);
    atomic_store(&prop->serial, ((uint32_t)strlen(value) << 24) | ((dirty + 1) & 0xffffff));
    wake(&prop->serial);
}

static int put(const char *key, const char *value)
{
    if (!*key || strlen(value) >= sizeof(((struct property *)0)->value)) return -1;
    struct node *node = (void *)area->data;
    // A dot-separated trie, with siblings in length-first lexical order.
    for (const char *p = key; *p;) {
        int length = strcspn(p, ".");
        if (!length) return -1;
        word *link = &node->children;
        while (*link) {
            node = (void *)(area->data + *link);
            int order = length - (int)node->length;
            if (!order) order = memcmp(p, node->name, length);
            if (!order) break;
            link = order < 0 ? &node->left : &node->right;
        }
        if (!*link) {
            uint32_t offset = allocate(sizeof(*node) + length + 1);
            if (!offset) return -1;
            node = (void *)(area->data + offset);
            node->length = length;
            memcpy(node->name, p, length);
            atomic_store_explicit(link, offset, memory_order_release);
        }
        p += length;
        if (*p) p++;
    }
    if (node->property) {
        // DevicePolicyManager and vold publish these read-only flags once.
        if (!strcmp(key, "ro.organization_owned") || !strcmp(key, "ro.fuse.bpf.is_running")) return -1;
        update((void *)(area->data + node->property), value);
    } else {
        uint32_t offset = allocate(sizeof(struct property) + strlen(key) + 1);
        if (!offset) return -1;
        struct property *prop = (void *)(area->data + offset);
        prop->serial = (uint32_t)strlen(value) << 24;
        strcpy(prop->name, key);
        strcpy(prop->value, value);
        atomic_store_explicit(&node->property, offset, memory_order_release);
    }
    return 0;
}

// Android property service v2 uses native-endian lengths, without NULs.
static int field(int fd, char *dst, size_t capacity)
{
    uint32_t n;
    if (recv(fd, &n, sizeof(n), MSG_WAITALL) != sizeof(n) || n >= capacity ||
        (n && recv(fd, dst, n, MSG_WAITALL) != n) || memchr(dst, 0, n)) return -1;
    dst[n] = 0;
    return 0;
}

static int permitted(uid_t uid, const char *key)
{
    if (uid == 1036) return !strcmp(key, "logd.ready");
    static const char *const root[] = {
        "servicemanager.ready", "hwservicemanager.ready", "debug.rulidot.test",
#ifdef RULIDROID_API37
        "hwservicemanager.disabled", "zygote.zygote_next.server_ready", "ro.fuse.bpf.is_running",
#endif
        "vold.has_adoptable", "vold.has_quota", "vold.has_reserved", "vold.has_compress",
        "sys.lmk.reportkills", "sys.lmk.minfree_levels",
        "service.sf.present_timestamp", "service.bootanim.exit", "service.bootanim.progress",
        NULL
    };
    static const char *const system[] = {
        "service.bootanim.exit",  // WindowManager enables the display after the boot animation.
        "sys.boot_completed", "dev.bootcomplete", "sys.user.0.ce_available", "sys.system_server.start_count", "sys.system_server.start_elapsed",
        "sys.system_server.start_uptime", "sys.system_server.crash_java",
        // StorageManagerService publishes this after querying the HEVC codecs.
        "sys.fuse.transcode_enabled",
        "sys.sysctl.extra_free_kbytes", "sys.rescue_boot_count", "sys.rescue_boot_start", "persist.sys.dalvik.vm.lib.2",
        "persist.sys.theme", "persist.sys.timezone", "persist.sys.locale", "persist.sys.language",
        "persist.sys.country", "persist.sys.localevar", "debug.tracing.battery_status", "debug.tracing.device_state",
        "debug.tracing.battery_stats.charging", "debug.tracing.plug_type",
        "debug.tracing.battery_stats.running", "debug.tracing.battery_stats.plugged",
        "debug.tracing.battery_stats.audio",
#ifdef RULIDROID_API37
        "crashrecovery.rescue_boot_count", "crashrecovery.rescue_boot_start",
        // Developer options resets these when its master switch is turned off.
        "persist.logd.size", "debug.hwui.force_dark", "debug.hwui.overdraw", "debug.hwui.profile",
        "debug.hwui.show_dirty_regions", "debug.hwui.show_layers_updates", "debug.hwui.show_non_rect_clip",
        "debug.layout", "debug.egl.force_msaa", "persist.sys.strictmode.visual",
        "debug.printing.logs.enabled", "persist.wm.debug.desktop_experience_devopts",
#endif
        "sys.retaildemo.enabled", "persist.sys.device_provisioned", "ro.organization_owned",
        "debug.tracing.battery_stats.wake_lock", "debug.tracing.battery_stats.brightness",
        "debug.tracing.battery_stats.screen", "debug.tracing.screen_brightness", "debug.tracing.screen_state",
        "debug.force_rtl", "persist.sys.lmk.reportkills", "persist.sys.displayinset.top",
        // Binder cache entries from API 34 plat_property_contexts.
        "cache_key.app_inactive", "cache_key.volume_list", "cache_key.package_info",
        "cache_key.location_enabled", "cache_key.display_info", "cache_key.get_packages_for_uid",
        "cache_key.has_system_feature",
        "cache_key.is_compat_change_enabled", "cache_key.is_interactive", "cache_key.is_power_save_mode",
        "cache_key.is_user_unlocked", NULL
    };
    if (uid != 0 && uid != 1000) return 0;
    static const char prefix[] = "cache_key.system_server.";
    if (uid == 1000 && !strncmp(key, prefix, sizeof(prefix) - 1) && key[sizeof(prefix) - 1])
        return 1;
    for (const char *const *name = uid == 0 ? root : system; *name; name++)
        if (!strcmp(key, *name)) return 1;
    return 0;
}

// These two services are normally started on demand by Android init.
// The request never supplies an executable path or an argument. A lazy
// service such as artd may have exited since the last Binder client.
static uint32_t start_service(const char *path, pid_t *pid)
{
    if (*pid) {
        int status;
        pid_t result = waitpid(*pid, &status, WNOHANG);
        if (!result) return 0;
        // Do not repeatedly relaunch a crashing service.
        if (result < 0 || !WIFEXITED(status) || WEXITSTATUS(status)) return 0x20;
    }
    char *const argv[] = { (char *)path, NULL };
    if (posix_spawn(pid, path, NULL, NULL, argv, environ)) {
        *pid = 0;
        return 0x20;
    }
    return 0;
}

// vold asks init to relabel user storage and waits for the path to appear
// in this property. Publish it only after the SDK's restorecon succeeds.
static int relabel_user_storage(const char *path)
{
    static const char *const dirs[] = {
        "/data/system_ce/0", "/data/misc_ce/0", "/data/vendor_ce/0",
        "/data/system_de/0", "/data/misc_de/0", "/data/vendor_de/0",
        "/data/user/0", "/data/user_de/0", "/data/media/0", NULL
    };
    if (!*path) return 0; // Reset the previous completion before a request.
    for (const char *const *dir = dirs; *dir; dir++) {
        if (strcmp(path, *dir)) continue;
        char *const argv[] = { "restorecon", "-R", (char *)*dir, NULL };
        pid_t pid;
        int status;
        if (posix_spawn(&pid, "/system/bin/restorecon", NULL, NULL, argv, environ) ||
            waitpid(pid, &status, 0) != pid || !WIFEXITED(status) || WEXITSTATUS(status))
            return -1;
        fprintf(stderr, "restorecon OK: %s\n", path);
        return 0;
    }
    return -1;
}

static uint32_t request(int fd, int framework)
{
    struct ucred peer;
    socklen_t size = sizeof(peer);
    struct timeval timeout = { .tv_sec = 2 };
    char key[128], value[92];
    uint32_t command;
    if (getsockopt(fd, SOL_SOCKET, SO_PEERCRED, &peer, &size) ||
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
        recv(fd, &command, 4, MSG_WAITALL) != 4) return 1;
    if (command != 0x00020001) return 3;
    if (field(fd, key, sizeof(key)) || field(fd, value, sizeof(value))) return 2;
    if (framework) {
        static pid_t artd, idmap;
        if (peer.uid == 0 && !strcmp(key, "ctl.interface_start") && !strcmp(value, "aidl/artd"))
            return start_service("/apex/com.android.art/bin/artd", &artd);
        if (peer.uid == 1000 && !strcmp(key, "ctl.start") && !strcmp(value, "idmap2d"))
            return start_service("/system/bin/idmap2d", &idmap);
#ifdef RULIDROID_API37
        if (peer.uid == 1000) {
            // No init-managed USB daemon. The host owns the independent
            // authenticated vsock transport for the lifetime of --adb.
            if ((!strcmp(key, "ctl.stop") || !strcmp(key, "ctl.start")) && !strcmp(value, "adbd"))
                return 0;
            // Developer options resets log persistence on resume. There is
            // no logpersistd here, so only accept requests to turn it off.
            if (!strcmp(key, "ctl.start") && !strcmp(value, "logd-reinit")) return 0;
            if (!*value && (!strcmp(key, "persist.logd.logpersistd.buffer") ||
                    !strcmp(key, "logd.logpersistd.buffer") || !strcmp(key, "persist.logd.logpersistd")))
                return 0;
            if (!strcmp(key, "logd.logpersistd") && (!*value || !strcmp(value, "stop") || !strcmp(value, "clear")))
                return 0;
        }
#endif
    }
    if (framework && peer.uid == 0 && !strcmp(key, "selinux.restorecon_recursive")) {
        if (relabel_user_storage(value)) return 0x18;
#ifdef RULIDROID_API37
    // The SDK runs traced as AID_NOBODY and signals readiness after bind.
    } else if (framework && !strcmp(key, "sys.trace.traced_started")) {
        if (peer.uid != 9999 || strcmp(value, "1")) return 0x18;
    // Only SystemUI can publish its visible task count. Its app ID is
    // assigned on first boot and can vary between user data images.
    } else if (framework && !strcmp(key, "debug.tracing.desktop_mode_visible_tasks")) {
        struct stat st;
        if (peer.uid < 10000 || stat("/data/user_de/0/com.android.systemui", &st)
                || st.st_uid != peer.uid || !*value || strspn(value, "0123456789") != strlen(value))
            return 0x18;
#endif
    } else if (!permitted(peer.uid, key)) {
        fprintf(stderr, "Property denied: uid=%d %s\n", peer.uid, key);
        return 0x18;
    }
    if (strpbrk(value, "\r\n") || put(key, value)) return 0x11;
    atomic_fetch_add_explicit(&area->serial, 1, memory_order_release);
    wake(&area->serial);
    printf("Property set: pid=%d uid=%d %s=%s\n", peer.pid, peer.uid, key, value);
    return 0;
}

static int initialize(void)
{
    area->used = sizeof(struct node) + sizeof(((struct property *)0)->value);
    area->serial = 1;
    area->magic = 0x504f5250;
    area->version = 0xfc6ed0ab;
    char line[4096];
    while (fgets(line, sizeof(line), stdin)) {
        char *value = strchr(line, '=');
        if (!value || *line == '#' || *line == ' ') continue;
        *value++ = 0;
        value[strcspn(value, "\r\n")] = 0;
        if (strlen(value) < 92 && put(line, value)) return 1;
    }
    return ferror(stdin) ? 1 : 0;
}

int main(int argc, char **argv)
{
    int framework = argc == 2 && !strcmp(argv[1], "--framework");
    int serve = framework || (argc == 2 && !strcmp(argv[1], "--serve"));
    if (argc != 1 && !serve) return 1;
    // The first invocation builds the property area for derive_classpath.
    // A second invocation can then serve it with the derived environment.
    int flags = O_RDWR | O_NOFOLLOW | (serve ? 0 : O_CREAT | O_EXCL);
    int file = open("/dev/__properties__", flags, 0444);
    if (file < 0 || (!serve && ftruncate(file, sizeof(*area)))) return 1;
    struct stat st;
    if (fstat(file, &st) || !S_ISREG(st.st_mode) || st.st_uid || st.st_size != sizeof(*area)) return 1;
    area = mmap(NULL, sizeof(*area), PROT_READ | PROT_WRITE, MAP_SHARED, file, 0);
    close(file);
    if (area == MAP_FAILED) return 1;
    if (!serve) return initialize();
    if (area->magic != 0x504f5250 || area->version != 0xfc6ed0ab) return 1;
    mode_t access_mode = 0660;
#ifdef RULIDROID_API37
    if (framework) access_mode = 0666; // SystemUI is outside the system group
#endif
    struct sockaddr_un addr = { AF_UNIX, "/dev/socket/property_service" };
    int listener = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (listener < 0 || bind(listener, (void *)&addr, sizeof(addr)) ||
        chown(addr.sun_path, 0, 1000) || chmod(addr.sun_path, access_mode) ||
        listen(listener, 8)) return 1;
    setvbuf(stdout, NULL, _IOLBF, 0);
    puts("Property service listening");
    for (;;) {
        int fd = accept4(listener, NULL, NULL, SOCK_CLOEXEC);
        if (fd < 0) {
            if (errno == EINTR) continue;
            return 1;
        }
        uint32_t result = request(fd, framework);
        send(fd, &result, sizeof(result), MSG_NOSIGNAL);
        close(fd);
    }
}
