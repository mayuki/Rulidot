// Host-only checks. Supply a private mapping instead of opening the guest file.
#define _GNU_SOURCE
#include <assert.h>
#include "../common/display-frames.h"

int main(void)
{
    static struct frames memory;
    static uint8_t plane[BYTES];
    frames = &memory;
    assert(!frame_slot(0));
    for (int i = 0; i < SLOTS; ++i)
        assert(frame_slot(i + 1) == &frames->slots[i]);
    assert(!frame_slot(SLOTS + 1));

    // Reusing one buffer resets its split flag without touching queued slots.
    frames->slots[0].split = 2;
    frames->slots[1].split = 1;
    struct slot *slot = frame_slot(2);
    assert(slot == &frames->slots[1] && slot->split == 0);
    assert(frames->slots[0].split == 2);

    // A short browser surface must clear the strip above it every time.
    const int top = 36, offset = top * WIDTH * 4;
    memset(frames->base[1], 7, BYTES);
    memset(plane, 42, BYTES);
    copy_plane(slot, false, top, plane, WIDTH);
    assert(!memcmp(frames->base[1], frames->image, offset));
    assert(!memcmp(frames->base[1] + offset, plane, BYTES - offset));
    memset(plane, 9, BYTES);
    copy_plane(slot, true, 0, plane, WIDTH);
    assert(!memcmp(frames->ui[1], plane, BYTES));
    assert(frames->base[1][BYTES - 1] == 42 && frames->base[0][offset] == 0);
    assert(frames->ui[0][0] == 0 && frames->image[0] == 0);
    // minigbm pads each 720-pixel row to 768 pixels. Never copy the padding.
    static uint8_t padded[HEIGHT][768 * 4];
    for (int y = 0; y < HEIGHT; ++y) {
        memset(padded[y], y % 255, WIDTH * 4);
        memset(padded[y] + WIDTH * 4, 255, (768 - WIDTH) * 4);
    }
    copy_plane(slot, false, top, padded, 768);
    assert(!memcmp(frames->base[1], frames->image, offset));
    for (int y = top; y < HEIGHT; ++y)
        assert(!memcmp(frames->base[1] + y * WIDTH * 4, padded[y - top], WIDTH * 4));
    return 0;
}
