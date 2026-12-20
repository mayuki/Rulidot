// Android 17 r06 SkiaGL. Move only the leading untransformed app and
// optional browser UI draws to the host. Skia draws the rest on clear black.
#include "layer-images.h"

extern void *eglGetCurrentContext(void);
extern void *eglGetProcAddress(const char *);
extern void glGetIntegerv(unsigned, int *);
extern void glGetFloatv(unsigned, float *);
extern unsigned char glIsEnabled(unsigned);
extern void glGetFramebufferAttachmentParameteriv(unsigned, unsigned, unsigned, int *);
extern void glGetVertexAttribiv(unsigned, unsigned, int *);
extern void glGetVertexAttribPointerv(unsigned, unsigned, void **);
extern void glGetBufferParameteriv(unsigned, unsigned, int *);
extern void glGetAttachedShaders(unsigned, int, int *, unsigned *);
extern void glGetShaderSource(unsigned, int, int *, char *);
extern int glGetUniformLocation(unsigned, const char *);
extern void glGetUniformfv(unsigned, int, float *);
extern void glGetUniformiv(unsigned, int, int *);

enum {
    TEXTURE_2D = 0xde1, EXTERNAL = 0x8d65, BINDING_2D = 0x8069, BINDING_EXTERNAL = 0x8d67,
    FRAMEBUFFER = 0x8d40, COLOR_ATTACHMENT0 = 0x8ce0, OBJECT_NAME = 0x8cd1, COLOR_BIT = 0x4000,
    COLOR_CLEAR_VALUE = 0xc22, VIEWPORT = 0xba2, TRIANGLE_STRIP = 5, CURRENT_PROGRAM = 0x8b8d,
    SCISSOR_TEST = 0xc11, BLEND = 0xbe2, ONE_MINUS_SRC_ALPHA = 0x303, FUNC_ADD = 0x8006,
    ARRAY_BUFFER = 0x8892, ARRAY_BINDING = 0x8894, BUFFER_SIZE = 0x8764, MAP_READ = 1,
    ATTR_BUFFER = 0x889f, ATTR_STRIDE = 0x8624, ATTR_POINTER = 0x8645, ATTR_ENABLED = 0x8622,
};
enum shader { OTHER, OPAQUE_2D, OPAQUE_EXTERNAL, PREMULTIPLIED };
static _Thread_local struct slot *output;
static _Thread_local int output_texture, next_vertex;
static _Thread_local void *output_image;

static int value(unsigned key)
{
    int v = 0;
    glGetIntegerv(key, &v);
    return v;
}

static int attachment(void)
{
    int texture = 0;
    if (value(0x8ca6)) // GL_FRAMEBUFFER_BINDING
        glGetFramebufferAttachmentParameteriv(FRAMEBUFFER, COLOR_ATTACHMENT0, OBJECT_NAME, &texture);
    return texture;
}

unsigned eglDestroyImageKHR(void *display, void *image)
{
    ORIGINAL(eglDestroyImageKHR);
    if (image && image == output_image) {
        output = NULL;
        output_image = NULL;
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
    if (target != TEXTURE_2D && target != EXTERNAL) return;
    void *context = eglGetCurrentContext();
    int texture = value(target == TEXTURE_2D ? BINDING_2D : BINDING_EXTERNAL);
    pthread_mutex_lock(&lock);
    for (int i = 0; i < 128; i++) {
        struct image *entry = &images[i];
        if (!entry->egl) continue;
        if (entry->context == context && entry->texture == texture) entry->texture = 0;
        if (entry->egl != image) continue;
        entry->texture = texture;
        entry->context = context;
        entry->target = target;
        if (target != TEXTURE_2D) continue;
        Description desc;
        AHardwareBuffer_describe(entry->buffer, &desc);
        if (desc.usage & LIVE_DISPLAY) {
            output = destination(entry->buffer, &desc);
            output_image = image;
            output_texture = texture;
            next_vertex = -1;
        }
    }
    pthread_mutex_unlock(&lock);
}

static void *source_buffer(unsigned target)
{
    int texture = value(target == TEXTURE_2D ? BINDING_2D : BINDING_EXTERNAL);
    if (!texture || texture == output_texture) return NULL;
    void *context = eglGetCurrentContext(), *buffer = NULL;
    pthread_mutex_lock(&lock);
    for (int i = 0; i < 128; i++) {
        struct image *entry = &images[i];
        if (entry->context != context || entry->texture != texture || entry->target != target) continue;
        buffer = entry->buffer;
        AHardwareBuffer_acquire(buffer);
        break;
    }
    pthread_mutex_unlock(&lock);
    return buffer;
}

// FNV-1a fingerprints of the exact generated GLSL from the pinned SDK.
// The shared vertex stage maps position and localCoord. The two opaque
// variants force alpha to 1, while the UI shader passes through RGBA.
// An unfamiliar program (including color conversion) stays in Skia.
static uint64_t shader_key(unsigned shader)
{
    char source[1024];
    int len = 0;
    glGetShaderSource(shader, sizeof(source), &len, source);
    uint64_t hash = 14695981039346656037ull;
    for (int i = 0; i < len; i++) hash = (hash ^ (unsigned char)source[i]) * 1099511628211ull;
    return hash;
}

static _Thread_local struct program {
    void *context;
    enum shader kind;
    int adjust, matrix, sampler;
} programs[128];

void glLinkProgram(unsigned id)
{
    ORIGINAL(glLinkProgram);
    original(id);
    if (!id || id >= 128) return;
    struct program *p = &programs[id];
    *p = (struct program){0};
    unsigned shaders[2];
    int count = 0;
    glGetAttachedShaders(id, 2, &count, shaders);
    if (count != 2) return;
    uint64_t a = shader_key(shaders[0]), b = shader_key(shaders[1]);
    if (a != 0x884e56f2048f64dfull) {
        if (b != 0x884e56f2048f64dfull) return;
        b = a;
    }
    switch (b) {
        case 0xe1864248238edab8ull: p->kind = OPAQUE_2D; break;
        case 0xc4e5ba285e4efb9dull: p->kind = OPAQUE_EXTERNAL; break;
        case 0xc68862baa7b35861ull: p->kind = PREMULTIPLIED; break;
        default: return;
    }
    p->adjust = glGetUniformLocation(id, "sk_RTAdjust");
    p->matrix = glGetUniformLocation(id, "umatrix_S1_c0");
    p->sampler = glGetUniformLocation(id, "uTextureSampler_0_S1");
    if (p->adjust >= 0 && p->matrix >= 0 && p->sampler >= 0) p->context = eglGetCurrentContext();
}

void glClear(unsigned mask)
{
    ORIGINAL(glClear);
    original(mask);
    if (!output) return;
    next_vertex = -1;
    if (attachment() != output_texture) return;
    output->split = 0;
    if (mask != COLOR_BIT || glIsEnabled(SCISSOR_TEST)) return;
    float color[4];
    glGetFloatv(COLOR_CLEAR_VALUE, color);
    if (!color[0] && !color[1] && !color[2] && !color[3]) next_vertex = 0;
}

// A texture strip uses interleaved positions, a packed color and local
// coordinates. Read just these 80 bytes from the currently bound Skia VBO.
static bool strip(int start, int top, int height)
{
    struct vertex { float x, y; uint32_t color; float s, t; };
    const int offsets[] = {0, 8, 12};
    int binding = value(ARRAY_BINDING);
    if (!binding) return false;
    for (int i = 0; i < 3; i++) {
        int buffer = 0, stride = 0, enabled = 0;
        void *offset = NULL;
        glGetVertexAttribiv(i, ATTR_BUFFER, &buffer);
        glGetVertexAttribiv(i, ATTR_STRIDE, &stride);
        glGetVertexAttribiv(i, ATTR_ENABLED, &enabled);
        glGetVertexAttribPointerv(i, ATTR_POINTER, &offset);
        if (!enabled || buffer != binding || stride != sizeof(struct vertex) ||
            (intptr_t)offset != offsets[i]) return false;
    }
    static _Thread_local void *(*map)(unsigned, intptr_t, intptr_t, unsigned);
    static _Thread_local unsigned char (*unmap)(unsigned);
    if (!map) map = eglGetProcAddress("glMapBufferRange");
    if (!unmap) unmap = eglGetProcAddress("glUnmapBuffer");
    int size = 0;
    glGetBufferParameteriv(ARRAY_BUFFER, BUFFER_SIZE, &size);
    int at = start * (int)sizeof(struct vertex);
    if (!map || !unmap || size < at + 4 * (int)sizeof(struct vertex)) return false;
    const struct vertex *v = map(ARRAY_BUFFER, at, 4 * sizeof(*v), MAP_READ);
    if (!v) return false;
    bool match = true;
    for (int i = 0; i < 4; i++) {
        float x = i < 2 ? 0 : WIDTH, y = i % 2 ? height : 0;
        if (v[i].x != x || v[i].y != top + y || v[i].s != x || v[i].t != y) match = false;
    }
    return unmap(ARRAY_BUFFER) && match;
}

static bool transfer(int start)
{
    unsigned id = value(CURRENT_PROGRAM);
    if (id >= 128) return false;
    struct program p = programs[id];
    if (p.kind == OTHER || p.context != eglGetCurrentContext() || attachment() != output_texture ||
        glIsEnabled(SCISSOR_TEST) || !glIsEnabled(BLEND)) return false;
    // Premultiplied source-over, with no masking or color correction.
    if (value(0x80c9) != 1 || value(0x80cb) != 1 || value(0x80c8) != ONE_MINUS_SRC_ALPHA ||
        value(0x80ca) != ONE_MINUS_SRC_ALPHA || value(0x8009) != FUNC_ADD || value(0x883d) != FUNC_ADD) return false;
    int viewport[4], sampler = -1;
    glGetIntegerv(VIEWPORT, viewport);
    glGetUniformiv(id, p.sampler, &sampler);
    if (viewport[0] || viewport[1] || viewport[2] != WIDTH || viewport[3] != HEIGHT ||
        sampler != 0 || value(0x84e0) != 0x84c0) return false;
    void *buffer = source_buffer(p.kind == OPAQUE_EXTERNAL ? EXTERNAL : TEXTURE_2D);
    if (!buffer) return false;
    Description desc;
    AHardwareBuffer_describe(buffer, &desc);
    bool result = false;
    if (desc.width != WIDTH || !desc.height || desc.height > HEIGHT || desc.stride < WIDTH ||
        desc.layers != 1 || (desc.usage & (PROTECTED | LIVE_DISPLAY)) ||
        (desc.format != RGBA && desc.format != RGBX)) goto done;
    bool ui = p.kind == PREMULTIPLIED;
    if (ui && desc.format != RGBA) goto done;
    int height = desc.height, top = ui ? 0 : HEIGHT - height;
    if (ui ? (height != HEIGHT && height != 36) : (start || (top != 0 && top != 36))) goto done;
    float adjust[4], matrix[9];
    glGetUniformfv(id, p.adjust, adjust);
    glGetUniformfv(id, p.matrix, matrix);
    const float projection[] = {2.f / WIDTH, -1, 2.f / HEIGHT, -1};
    const float uv[] = {1.f / WIDTH, 0, 0, 0, 1.f / height, 0, 0, 0, 1};
    if (memcmp(adjust, projection, sizeof(adjust)) || memcmp(matrix, uv, sizeof(matrix)) ||
        !strip(start, top, height)) goto done;
    if (height == 36 && output->split) {
        output->rows = height;
        goto done;
    }
    if (ui != (start == 4)) goto done;
    void *pixels = NULL;
    if (AHardwareBuffer_lock(buffer, 3, -1, NULL, &pixels)) goto done;
    copy_plane(output, ui, top, pixels, desc.stride);
    if (AHardwareBuffer_unlock(buffer, NULL)) goto done;
    output->split = ui ? 2 : 1;
    output->rows = 0;
    result = true;
done:
    AHardwareBuffer_release(buffer);
    return result;
}

void glDrawArrays(unsigned mode, int start, int count)
{
    ORIGINAL(glDrawArrays);
    if (output) {
        if (output->split) output->rows = HEIGHT;
        if (next_vertex >= 0 && mode == TRIANGLE_STRIP && start == next_vertex && count == 4 &&
            transfer(start)) {
            next_vertex += 4;
            return;
        }
        next_vertex = -1;
    }
    original(mode, start, count);
}

void glDrawElements(unsigned mode, int count, unsigned type, const void *indices)
{
    ORIGINAL(glDrawElements);
    next_vertex = -1;
    if (output && output->split) output->rows = HEIGHT;
    original(mode, count, type, indices);
}
