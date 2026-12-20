// EGLImage lifetime and the tagged non-secure mirror shared by both render engines.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <pthread.h>
#include "display-frames.h"

// NDK ABI. As in ipv4.c, imports resolve against the pinned image.
typedef struct {
    uint32_t width, height, layers, format;
    uint64_t usage;
    uint32_t stride, reserved;
    uint64_t reserved2;
} Description;
extern void *ANativeWindowBuffer_getHardwareBuffer(void *);
extern void AHardwareBuffer_describe(void *, Description *);
extern int AHardwareBuffer_getId(void *, uint64_t *);
extern void AHardwareBuffer_acquire(void *);
extern void AHardwareBuffer_release(void *);
extern int AHardwareBuffer_lock(void *, uint64_t, int, const void *, void **);
extern int AHardwareBuffer_unlock(void *, int *);

enum { EGL_NATIVE_BUFFER_ANDROID = 0x3140, RGBA = 1, RGBX = 2, PROTECTED = 0x4000, LIVE_DISPLAY = 0x10000000 };

static struct slot *destination(void *buffer, const Description *desc)
{
    uint64_t id;
    if (desc->usage != (LIVE_DISPLAY | 0x303) || desc->width != WIDTH || desc->height != HEIGHT ||
        desc->format != RGBA || AHardwareBuffer_getId(buffer, &id)) return NULL;
    return frame_slot(id);
}

// Image creation also occurs on the cache worker. Retain a source under
// the same lock before using it on the GLES thread.
struct image {
    void *egl, *buffer;
    // Skia caches textures, so the binding may precede the draw.
    void *context;
    int texture;
    unsigned target;
};
static struct image images[128];
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static void forget(void *image)
{
    for (int i = 0; i < 128; ++i) {
        if (images[i].egl != image) continue;
        AHardwareBuffer_release(images[i].buffer);
        images[i] = (struct image){0};
        return;
    }
}

#define ORIGINAL(name) static _Thread_local __typeof__(&name) original; if (!original) original = dlsym(RTLD_NEXT, #name)

void *eglCreateImageKHR(void *display, void *context, int target, void *client, const int *attr)
{
    ORIGINAL(eglCreateImageKHR);
    void *image = original(display, context, target, client, attr);
    if (image && client && target == EGL_NATIVE_BUFFER_ANDROID) {
        void *buffer = ANativeWindowBuffer_getHardwareBuffer(client);
        pthread_mutex_lock(&lock);
        forget(image);
        if (buffer) for (int i = 0; i < 128; ++i) {
            if (images[i].egl) continue;
            AHardwareBuffer_acquire(buffer);
            images[i] = (struct image){.egl = image, .buffer = buffer};
            break;
        }
        pthread_mutex_unlock(&lock);
    }
    return image;
}
