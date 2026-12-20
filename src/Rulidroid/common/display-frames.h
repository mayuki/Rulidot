// Shared memory layout and plane writes for the guest display client.
// The caller validates dimensions, format and stride before mapping a buffer.
#ifndef RULIDOT_DISPLAY_FRAMES_H
#define RULIDOT_DISPLAY_FRAMES_H

#include <fcntl.h>
#include <stdint.h>
#include <stdbool.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

enum { WIDTH = 720, HEIGHT = 1280, BYTES = WIDTH * HEIGHT * 4, SLOTS = 4 };

// Each slot belongs to one ImageReader buffer until that reader closes.
// Android's buffer queue prevents reuse until LiveDisplay receives NEXT.
// Offset zero is reserved for the normal image or transparent overlay.
struct slot { uint64_t id; int32_t split, rows; };
struct frames {
    uint8_t image[BYTES], base[SLOTS][BYTES], ui[SLOTS][BYTES];
    struct slot slots[SLOTS];
};

_Static_assert(sizeof(struct slot) == 16 && sizeof(struct frames) == (2 * SLOTS + 1) * BYTES + SLOTS * 16,
               "Layout must match LiveDisplay and AndroidFrame");
static struct frames *frames;

static struct slot *frame_slot(uint64_t id)
{
    if (!id) return NULL;
    if (!frames) {
        int fd = open("/dev/shm/android.rgba", O_RDWR | O_CLOEXEC);
        if (fd < 0) return NULL;
        void *ptr = MAP_FAILED;
        if (lseek(fd, 0, SEEK_END) == sizeof(*frames))
            ptr = mmap(NULL, sizeof(*frames), PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
        close(fd);
        if (ptr == MAP_FAILED) return NULL;
        frames = ptr;
    }
    for (int i = 0; i < SLOTS; ++i) {
        struct slot *slot = &frames->slots[i];
        if (!slot->id || slot->id == id) {
            slot->split = 0;
            slot->id = id;
            return slot;
        }
    }
    return NULL;
}

static void copy_plane(struct slot *output, bool ui, int top, const void *data, size_t stride)
{
    int index = output - frames->slots;
    uint8_t *dest = ui ? frames->ui[index] : frames->base[index];
    // A browser SurfaceView may start immediately below the status bar.
    size_t offset = top * WIDTH * 4;
    if (offset) memset(dest, 0, offset);
    if (stride == WIDTH) memcpy(dest + offset, data, BYTES - offset);
    else for (int y = top; y < HEIGHT; y++)
        memcpy(dest + y * WIDTH * 4, (const uint8_t *)data + (y - top) * stride * 4, WIDTH * 4);
}

#endif
