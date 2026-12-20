// ARM64 adapter for SwiftShader's gralloc0 lock calls. Buffer allocation,
// import, lifetime and CPU mapping all belong to the SDK's minigbm mapper.
#define _GNU_SOURCE

#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <unistd.h>

struct rect { int left, top, right, bottom; };

// Stable C ABI prefix from graphics/mapper/stable-c/IMapper.h.
struct mapper {
    uint32_t version;
    void *import_buffer, *free_buffer, *transport_size;
    int (*lock)(const void *, uint64_t, struct rect, int, void **);
    int (*unlock)(const void *, int *);
};

extern int AIMapper_loadIMapper(struct mapper **);
static struct mapper *mapper;
__attribute__((constructor)) static void load_mapper(void)
{
    if (AIMapper_loadIMapper(&mapper) || !mapper || mapper->version != 5) mapper = 0;
}

static int lock_buffer(const void *module, const void *buffer, int usage,
                       int x, int y, int w, int h, void **addr)
{
    if (!mapper) return -ENODEV;
    struct rect area = {x, y, x + w, y + h};
    return mapper->lock(buffer, usage & 0xff, area, -1, addr) ? -EINVAL : 0;
}

static int unlock_buffer(const void *module, const void *buffer)
{
    if (!mapper) return -ENODEV;
    int fd = -1;
    if (mapper->unlock(buffer, &fd)) return -EINVAL;
    if (fd < 0) return 0;
    struct pollfd fence = { .fd = fd, .events = POLLIN };
    int result = poll(&fence, 1, 3000);
    close(fd);
    return result > 0 && (fence.revents & POLLIN) ? 0 : -EIO;
}

// hardware.h and gralloc.h LP64 prefix. No allocation device is exposed.
struct module {
    uint32_t tag;
    uint16_t version, hal_version;
    const char *id, *name, *author;
    void *methods, *dso;
    uint64_t reserved[25];
    void *register_buffer, *unregister_buffer;
    __typeof__(&lock_buffer) lock;
    __typeof__(&unlock_buffer) unlock;
    void *unused[16];
};

struct module HMI = {
    .tag = 0x48574d54, .hal_version = 0x100, .id = "gralloc",
    .name = "Rulidroid minigbm bridge", .author = "Rulidroid",
    .lock = lock_buffer, .unlock = unlock_buffer,
};
