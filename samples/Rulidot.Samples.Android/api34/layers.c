// Android 14 r04 SurfaceFlinger, GLESRenderEngine only. Split an opaque
// 1:1 background from a transparent render target. Keep ordinary GLES for
// all other draws, including the status bar, effects and transitions.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdbool.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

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

extern void glGetIntegerv(unsigned, int *);
extern void glGetFloatv(unsigned, float *);
extern unsigned char glIsEnabled(unsigned);
extern void glGetVertexAttribiv(unsigned, unsigned, int *);
extern void glGetVertexAttribPointerv(unsigned, unsigned, void **);
extern int glGetUniformLocation(unsigned, const char *);
extern void glGetUniformfv(unsigned, int, float *);
extern void glGetProgramiv(unsigned, unsigned, int *);
extern void glGetFramebufferAttachmentParameteriv(unsigned, unsigned, unsigned, int *);

enum { WIDTH = 720, HEIGHT = 1280, BYTES = WIDTH * HEIGHT * 4, SLOTS = 4 };
enum { EGL_NATIVE_BUFFER_ANDROID = 0x3140, GL_TEXTURE_2D = 0xde1, GL_TEXTURE_EXTERNAL_OES = 0x8d65,
       GL_TRIANGLE_FAN = 6, GL_COLOR_BUFFER_BIT = 0x4000, GL_BLEND = 0xbe2, GL_SCISSOR_TEST = 0xc11,
       GL_FRAMEBUFFER = 0x8d40, GL_COLOR_ATTACHMENT0 = 0x8ce0, GL_FRAMEBUFFER_ATTACHMENT_OBJECT_NAME = 0x8cd1 };
enum {
    GL_TEXTURE_BINDING_2D = 0x8069,
    GL_TEXTURE_BINDING_EXTERNAL_OES = 0x8d67,
    GL_FRAMEBUFFER_BINDING = 0x8ca6,
    GL_COLOR_CLEAR_VALUE = 0xc22,
    GL_CURRENT_PROGRAM = 0x8b8d,
    GL_VIEWPORT = 0xba2,
    GL_ACTIVE_UNIFORMS = 0x8b86,
    GL_VERTEX_ATTRIB_ARRAY_BUFFER_BINDING = 0x889f,
    GL_VERTEX_ATTRIB_ARRAY_STRIDE = 0x8624,
    GL_VERTEX_ATTRIB_ARRAY_TYPE = 0x8625,
    GL_VERTEX_ATTRIB_ARRAY_SIZE = 0x8623,
    GL_VERTEX_ATTRIB_ARRAY_ENABLED = 0x8622,
    GL_FLOAT = 0x1406,
    GL_VERTEX_ATTRIB_ARRAY_POINTER = 0x8645,
    GL_BLEND_SRC_RGB = 0x80c9,
    GL_BLEND_DST_RGB = 0x80c8,
    GL_BLEND_SRC_ALPHA = 0x80cb,
    GL_BLEND_DST_ALPHA = 0x80ca,
    GL_BLEND_EQUATION_RGB = 0x8009, GL_BLEND_EQUATION_ALPHA = 0x883d,
    GL_FUNC_ADD = 0x8006, GL_ONE_MINUS_SRC_ALPHA = 0x303
};
enum { RGBA = 1, RGBX = 2, PROTECTED = 0x4000, LIVE_DISPLAY = 0x10000000 };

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

static struct slot *destination(void *buffer, const Description *desc)
{
    uint64_t id;
    if (desc->usage != (LIVE_DISPLAY | 0x303) || desc->width != WIDTH || desc->height != HEIGHT ||
        desc->format != RGBA || AHardwareBuffer_getId(buffer, &id) || !id) return NULL;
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

// Image creation also occurs on the cache worker. Retain a source under
// the same lock before using it on the GLES thread.
struct image { void *egl, *buffer; };
static struct image images[128];
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static _Thread_local struct slot *output;
static _Thread_local void *source, *target_image;
static _Thread_local int target_texture, source_texture;
static _Thread_local bool first;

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
            images[i] = (struct image){image, buffer};
            break;
        }
        pthread_mutex_unlock(&lock);
    }
    return image;
}

unsigned eglDestroyImageKHR(void *display, void *image)
{
    ORIGINAL(eglDestroyImageKHR);
    // The render engine releases its output image after submitting this
    // frame. Later GLES work must never modify a queued buffer's metadata.
    if (image && image == target_image) {
        first = false;
        output = NULL;
        target_image = NULL;
        if (source) AHardwareBuffer_release(source);
        source = NULL;
    }
    pthread_mutex_lock(&lock);
    if (image) forget(image);
    pthread_mutex_unlock(&lock);
    return original(display, image);
}

void glEGLImageTargetTexture2DOES(unsigned target, void *image)
{
    ORIGINAL(glEGLImageTargetTexture2DOES);
    original(target, image);
    void *buffer = NULL;
    pthread_mutex_lock(&lock);
    for (int i = 0; image && i < 128; ++i)
        if (images[i].egl == image) { buffer = images[i].buffer; break; }
    if (buffer) AHardwareBuffer_acquire(buffer);
    pthread_mutex_unlock(&lock);
    if (target == GL_TEXTURE_2D) {
        first = false;
        output = NULL;
        target_image = image;
        if (buffer) {
            Description desc;
            AHardwareBuffer_describe(buffer, &desc);
            output = destination(buffer, &desc);
            if (output) glGetIntegerv(GL_TEXTURE_BINDING_2D, &target_texture);
        }
    } else if (target == GL_TEXTURE_EXTERNAL_OES) {
        if (source) AHardwareBuffer_release(source);
        source = buffer;
        buffer = NULL;
        glGetIntegerv(GL_TEXTURE_BINDING_EXTERNAL_OES, &source_texture);
    }
    if (buffer) AHardwareBuffer_release(buffer);
}

void glClear(unsigned mask)
{
    ORIGINAL(glClear);
    original(mask);
    first = false;
    if (source) AHardwareBuffer_release(source);
    source = NULL;
    if (!output || mask != GL_COLOR_BUFFER_BIT || glIsEnabled(GL_SCISSOR_TEST)) return;
    int framebuffer = 0, texture = 0;
    glGetIntegerv(GL_FRAMEBUFFER_BINDING, &framebuffer);
    if (!framebuffer) return;
    glGetFramebufferAttachmentParameteriv(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0,
        GL_FRAMEBUFFER_ATTACHMENT_OBJECT_NAME, &texture);
    if (!texture || texture != target_texture) return;
    float color[4];
    glGetFloatv(GL_COLOR_CLEAR_VALUE, color);
    first = !color[0] && !color[1] && !color[2] && !color[3];
}

static bool ordinary_quad(int height, int top, bool blend)
{
    int texture = 0, program = 0, uniforms = 0, viewport[4];
    glGetIntegerv(GL_TEXTURE_BINDING_EXTERNAL_OES, &texture);
    glGetIntegerv(GL_CURRENT_PROGRAM, &program);
    glGetIntegerv(GL_VIEWPORT, viewport);
    if (texture != source_texture || !program || viewport[0] || viewport[1] ||
        viewport[2] != WIDTH || viewport[3] != HEIGHT || glIsEnabled(GL_BLEND) != blend ||
        glIsEnabled(GL_SCISSOR_TEST)) return false;

    // Reject color transforms, layer alpha, rounded corners and filtering
    // transforms. These are distinct GLESRenderEngine shader variants.
    glGetProgramiv(program, GL_ACTIVE_UNIFORMS, &uniforms);
    int projection = glGetUniformLocation(program, "projection");
    int uv = glGetUniformLocation(program, "texture");
    if (uniforms != 3 || projection < 0 || uv < 0 || glGetUniformLocation(program, "sampler") < 0) return false;
    float p[16], t[16];
    glGetUniformfv(program, projection, p);
    glGetUniformfv(program, uv, t);
    const float identity[16] = {1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1};
    const float ortho[16] = {2.f/WIDTH,0,0,0, 0,2.f/HEIGHT,0,0, 0,0,-2,0, -1,-1+2.f*top/HEIGHT,-1,1};
    for (int i = 0; i < 16; ++i)
        if (t[i] != identity[i] || p[i] != ortho[i]) return false;

    // Only read client arrays in the fixed mesh format used by this renderer.
    const float xy[8] = {0,0, 0,height, WIDTH,height, WIDTH,0};
    const float st[8] = {0,0, 0,1, 1,1, 1,0};
    for (int i = 0; i < 2; ++i) {
        int vbo = -1, stride = 0, type = 0, size = 0, enabled = 0;
        glGetVertexAttribiv(i, GL_VERTEX_ATTRIB_ARRAY_BUFFER_BINDING, &vbo);
        glGetVertexAttribiv(i, GL_VERTEX_ATTRIB_ARRAY_STRIDE, &stride);
        glGetVertexAttribiv(i, GL_VERTEX_ATTRIB_ARRAY_TYPE, &type);
        glGetVertexAttribiv(i, GL_VERTEX_ATTRIB_ARRAY_SIZE, &size);
        glGetVertexAttribiv(i, GL_VERTEX_ATTRIB_ARRAY_ENABLED, &enabled);
        if (vbo || stride != 24 || type != GL_FLOAT || size != 2 || !enabled) return false;
        void *data = NULL;
        glGetVertexAttribPointerv(i, GL_VERTEX_ATTRIB_ARRAY_POINTER, &data);
        if (!data) return false;
        for (int j = 0; j < 8; ++j)
            if (((float *)data)[j/2*6 + j%2] != (i ? st[j] : xy[j])) return false;
    }
    return true;
}

// Preserve order. Only a contiguous prefix may move to the host. GLES
// composites everything else into its transparent target as usual.
static bool transfer(bool ui)
{
    if (!source) return false;
    Description desc;
    AHardwareBuffer_describe(source, &desc);
    if (desc.width != WIDTH || !desc.height || desc.height > HEIGHT ||
        desc.stride != WIDTH || desc.layers != 1 || (desc.usage & (PROTECTED | LIVE_DISPLAY)) ||
        (desc.format != RGBA && desc.format != RGBX)) return false;
    int top = HEIGHT - desc.height;
    if (!ordinary_quad(desc.height, top, ui)) return false;
    if (ui) {
        if (top || desc.format != RGBA) return false;
        // Premultiplied source-over, for both RGB and alpha.
        int sr, dr, sa, da, rgb, alpha;
        glGetIntegerv(GL_BLEND_SRC_RGB, &sr);
        glGetIntegerv(GL_BLEND_DST_RGB, &dr);
        glGetIntegerv(GL_BLEND_SRC_ALPHA, &sa);
        glGetIntegerv(GL_BLEND_DST_ALPHA, &da);
        glGetIntegerv(GL_BLEND_EQUATION_RGB, &rgb);
        glGetIntegerv(GL_BLEND_EQUATION_ALPHA, &alpha);
        if (sr != 1 || sa != 1 || dr != GL_ONE_MINUS_SRC_ALPHA || da != GL_ONE_MINUS_SRC_ALPHA ||
            rgb != GL_FUNC_ADD || alpha != GL_FUNC_ADD) return false;
    }
    void *data = NULL;
    if (AHardwareBuffer_lock(source, 3, -1, NULL, &data)) return false;
    int index = output - frames->slots;
    uint8_t *dest = ui ? frames->ui[index] : frames->base[index];
    // A browser SurfaceView may start immediately below the status bar.
    size_t offset = top * WIDTH * 4;
    if (offset) memset(dest, 0, offset);
    memcpy(dest + offset, data, BYTES - offset);
    if (AHardwareBuffer_unlock(source, NULL)) return false;
    output->rows = 0;
    output->split = ui ? 2 : 1;
    return true;
}

void glDrawArrays(unsigned mode, int start, int count)
{
    ORIGINAL(glDrawArrays);
    bool candidate = first;
    first = false;
    bool quad = mode == GL_TRIANGLE_FAN && !start && count == 4;
    if (candidate && quad && transfer(false)) return;
    if (quad && output && output->split == 1 && !output->rows && transfer(true)) return;
    if (output && output->split && output->rows != HEIGHT) {
        // This image's status bar occupies just the top 36 rows. Any
        // additional geometry outside that rectangle needs the full plane.
        output->rows = quad && source && ordinary_quad(36, 0, true) ? 36 : HEIGHT;
    }
    original(mode, start, count);
}

void glDrawElements(unsigned mode, int count, unsigned type, const void *indices)
{
    ORIGINAL(glDrawElements);
    first = false;
    if (output && output->split) output->rows = HEIGHT;
    original(mode, count, type, indices);
}
