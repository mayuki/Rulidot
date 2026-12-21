// Android 17 r06, arm64. Rasterize coverage on the host and keep the
// original Canvas responsible for its clip, paint, compositing and order.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <jni.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <stdbool.h>
#include <stdint.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

extern __attribute__((weak)) int __android_log_print(int, const char *, const char *, ...);
extern int gettid(void);

enum { ROUND = 0x31414352, PATH = 0x31504352, MAX_VERBS = 256 };
struct shape {
    uint32_t magic, width, height;
    union {
        struct { float rx, ry; };
        struct { uint32_t count, fill; };
    };
};
struct verb { uint32_t op; float p[6]; };
_Static_assert(sizeof(struct verb) == 28, "CanvasShape.VerbBytes");
_Static_assert(sizeof(struct shape) == 20, "CanvasShape.Length");

static bool fetch(const struct shape *shape, size_t request, void *dst)
{
    struct { uint16_t family, reserved; uint32_t port, cid, zero; } host = {40, 0, 7301, 2, 0};
    int fd = socket(40, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return false;
    struct timeval limit = { .tv_usec = 250000 };
    int size = shape->width * shape->height;
    bool ok = !setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof(limit)) &&
        !setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof(limit)) &&
        !connect(fd, (void *)&host, sizeof(host)) &&
        send(fd, shape, request, MSG_NOSIGNAL) == (ssize_t)request &&
        recv(fd, dst, size, MSG_WAITALL) == size;
    close(fd);
    return ok;
}

struct info { uint32_t width, height, stride, format, flags; };
static void *(*acquire)(JNIEnv *, jobject);
static struct info (*describe)(void *);
static void *(*pixels)(void *);
static void (*release)(void *);
static jclass bitmap;
static jobject alpha8;
static jmethodID create;
static jfieldID handle;

static bool init(JNIEnv *e)
{
    acquire = dlsym(RTLD_NEXT, "ABitmap_acquireBitmapFromJava");
    describe = dlsym(RTLD_NEXT, "ABitmap_getInfo");
    pixels = dlsym(RTLD_NEXT, "ABitmap_getPixels");
    release = dlsym(RTLD_NEXT, "ABitmap_releaseRef");
    if (!acquire || !describe || !pixels || !release) return false;
    jclass bm = (*e)->FindClass(e, "android/graphics/Bitmap");
    if (!bm) return false;
    jclass config = (*e)->FindClass(e, "android/graphics/Bitmap$Config");
    if (!config) return false;
    jfieldID field = (*e)->GetStaticFieldID(e, config, "ALPHA_8", "Landroid/graphics/Bitmap$Config;");
    if (!field) return false;
    create = (*e)->GetStaticMethodID(e, bm, "createBitmap", "(IILandroid/graphics/Bitmap$Config;)Landroid/graphics/Bitmap;");
    if (!create) return false;
    handle = (*e)->GetFieldID(e, bm, "mNativePtr", "J");
    if (!handle) return false;
    jobject config_value = (*e)->GetStaticObjectField(e, config, field);
    if (!config_value) return false;
    bitmap = (*e)->NewGlobalRef(e, bm);
    if (!bitmap) return false;
    alpha8 = (*e)->NewGlobalRef(e, config_value);
    return bitmap && alpha8;
}

// Cache misses never wait for the host in a FastNative call. The app
// draws normally until the next use after the native worker has exited.
// Only the main thread creates or releases the Java bitmap references.
enum { SLOTS = 8, MAX_REQUESTS = 3 };
enum state { EMPTY, FETCHING, READY, FAILED, CACHED };
struct key {
    uint32_t generation, fill;
    float sx, sy, w, h;
};
struct entry {
    _Atomic enum state state;
    struct key key;
    float left, top;
    struct shape shape;
    struct verb verbs[MAX_VERBS];
    void *data;
    jobject ref;
    jlong ptr;
};
_Static_assert(offsetof(struct entry, verbs) == offsetof(struct entry, shape) + 20, "contiguous request");
static struct entry masks[SLOTS];
static unsigned victim, requests;
static bool disabled, logged;

static void *worker(void *arg)
{
    struct entry *slot = arg;
    size_t size = sizeof(slot->shape);
    if (slot->shape.magic == PATH) size += slot->shape.count * sizeof(struct verb);
    slot->data = malloc(slot->shape.width * slot->shape.height);
    bool ok = slot->data && fetch(&slot->shape, size, slot->data);
    if (!ok) {
        free(slot->data);
        slot->data = NULL;
    }
    atomic_store(&slot->state, ok ? READY : FAILED);
    return NULL;
}

static struct entry *lookup(struct key key)
{
    for (int i = 0; i < SLOTS; ++i)
        if (masks[i].state && !memcmp(&masks[i].key, &key, sizeof(key))) return &masks[i];
    return NULL;
}

static void submit(JNIEnv *e, struct key key, struct shape shape, struct verb *verbs, float x, float y)
{
    if (requests >= MAX_REQUESTS) return;
    // After initial warmup, only promote geometry seen twice. Otherwise
    // a continuously changing path could start a worker every frame.
    static struct key candidates[16];
    static unsigned candidate;
    if (victim >= SLOTS) {
        bool repeat = false;
        for (int i = 0; i < 16; i++)
            if (!memcmp(&candidates[i], &key, sizeof(key))) { repeat = true; break; }
        if (!repeat) { candidates[candidate++ % 16] = key; return; }
    }
    struct entry *slot = &masks[victim % SLOTS];
    if (slot->state == FETCHING) return;
    victim++;
    requests++;
    if (slot->ref) (*e)->DeleteGlobalRef(e, slot->ref);
    free(slot->data);
    slot->ref = NULL;
    slot->data = NULL;
    slot->key = key;
    slot->left = x;
    slot->top = y;
    slot->shape = shape;
    if (verbs) memcpy(slot->verbs, verbs, shape.count * sizeof(*verbs));
    slot->state = FETCHING;
    pthread_t thread;
    if (!pthread_create(&thread, NULL, worker, slot)) pthread_detach(thread);
    else slot->state = FAILED;
}

static bool materialize(JNIEnv *e, struct entry *slot)
{
    if (!slot) return false;
    if (slot->state == CACHED) return true;
    if (slot->state != READY || (*e)->ExceptionCheck(e)) return false;
    disabled = true;
    if (!bitmap && !init(e)) goto failed;
    struct shape key = slot->shape;
    jobject image = (*e)->CallStaticObjectMethod(e, bitmap, create, key.width, key.height, alpha8);
    if (!image) goto failed;
    jlong ptr = (*e)->GetLongField(e, image, handle);
    if (!ptr) goto failed;
    void *buffer = acquire(e, image);
    if (!buffer) goto failed;
    struct info info = describe(buffer);
    void *data = pixels(buffer);
    bool ok = info.width == key.width && info.height == key.height &&
        info.format == 8 && info.stride >= key.width && data;
    if (ok) {
        for (unsigned y = 0; y < key.height; y++)
            memcpy((uint8_t *)data + y * info.stride, (uint8_t *)slot->data + y * key.width, key.width);
    }
    release(buffer);
    if (!ok) goto failed;
    slot->ref = (*e)->NewGlobalRef(e, image);
    if (!slot->ref) goto failed;
    slot->ptr = ptr;
    free(slot->data);
    slot->data = NULL;
    slot->state = CACHED;
    disabled = false;
    if (!logged && __android_log_print) {
        __android_log_print(4, "RulidroidCanvas", "Using host GPU coverage");
        logged = true;
    }
    return true;
failed:
    if ((*e)->ExceptionCheck(e)) (*e)->ExceptionClear(e);
    return false;
}

#define CANVAS JNIEnv *e, jclass cls, jlong c
#define RECT float l, float t, float r, float b
static void (*circle)(CANVAS, float, float, float, jlong);
static void (*oval)(CANVAS, RECT, jlong);
static void (*round_rect)(CANVAS, RECT, float, float, jlong);
static void (*blit)(CANVAS, jlong, float, float, float, float, RECT, jlong, int, int);
static void (*matrix)(jlong, float *);
static int (*flags)(jlong), (*style)(jlong);
static _Thread_local jlong window;

// Only the raster Canvas bound to an app window, never a recording
// canvas, an offscreen bitmap, or the framework's RenderThread.
bool ACanvas_setBuffer(jlong canvas, void *buffer, int dataspace)
{
    static _Thread_local __typeof__(&ACanvas_setBuffer) original;
    if (!original) original = dlsym(RTLD_NEXT, "ACanvas_setBuffer");
    bool ok = original(canvas, buffer, dataspace);
    window = ok && buffer && getuid() >= 10000 && gettid() == getpid() ? canvas : 0;
    if (window) requests = 0;
    return ok;
}

static bool eligible(jlong c, jlong paint, float *m)
{
    if (!window || disabled || c != window || !paint || !flags || !style || !matrix || !blit ||
        !(flags(paint) & 1) || style(paint)) return false;
    // SkPaint in the pinned image starts with six nullable effects
    // (including shader, blender, path effect and image/mask filters).
    uintptr_t effects[6];
    memcpy(effects, (const void *)paint, sizeof(effects));
    for (int i = 0; i < 6; i++) if (effects[i]) return false;
    matrix(c, m);
    return m[0] >= 1.f/64 && m[0] <= 64 && m[4] >= 1.f/64 && m[4] <= 64 &&
        m[2] >= -65536 && m[2] <= 65536 && m[5] >= -65536 && m[5] <= 65536 &&
        !m[1] && !m[3] && !m[6] && !m[7] && m[8] == 1;
}

static bool draw(CANVAS, RECT, float rx, float ry, jlong paint)
{
    float m[16];
    if (!eligible(c, paint, m)) return false;
    float w = (r - l) * m[0], h = (b - t) * m[4];
    float x = l * m[0] + m[2], y = t * m[4] + m[5];
    if (!(w >= 16 && h >= 16 && w <= 1024 && h <= 1024 && x >= 0 && y >= 0 &&
          x <= 4096 && y <= 4096 && rx > 0 && ry > 0 && rx <= (r-l)*.5f && ry <= (b-t)*.5f) ||
        w != (int)w || h != (int)h || x != (int)x || y != (int)y) return false;
    struct key key = {0, 0, rx * m[0], ry * m[4], w, h};
    struct entry *slot = lookup(key);
    if (!slot) submit(e, key, (struct shape){ROUND, w, h, .rx = key.sx, .ry = key.sy}, NULL, 0, 0);
    if (!materialize(e, slot)) return false;
    blit(e, cls, c, slot->ptr, 0, 0, w, h, l, t, r, b, paint, 0, 0);
    return true;
}

static void draw_circle(CANVAS, float x, float y, float radius, jlong paint)
{
    if (!draw(e, cls, c, x-radius, y-radius, x+radius, y+radius, radius, radius, paint))
        circle(e, cls, c, x, y, radius, paint);
}
static void draw_oval(CANVAS, RECT, jlong paint)
{
    if (!draw(e, cls, c, l, t, r, b, (r-l)*.5f, (b-t)*.5f, paint))
        oval(e, cls, c, l, t, r, b, paint);
}
static void draw_round_rect(CANVAS, RECT, float rx, float ry, jlong paint)
{
    if (!draw(e, cls, c, l, t, r, b, rx, ry, paint))
        round_rect(e, cls, c, l, t, r, b, rx, ry, paint);
}

// Android's PathIterator writes the previous point before the controls
// and end point, except for MOVE. Normalize into a device-pixel tile.
// Animated translations reuse a tile without sending another path.
static void (*path_draw)(CANVAS, jlong, jlong);
static uint32_t (*generation)(jlong), (*fill_type)(jlong);
static jlong (*make_iterator)(JNIEnv *, jclass, jlong);
static int (*next_verb)(jlong, float *);
static jlong (*get_finalizer)(JNIEnv *, jclass);
static jclass iterator_class;

static void record(JNIEnv *e, jlong path, struct key key)
{
    if (requests >= MAX_REQUESTS) return;
    void (*destroy)(jlong) = (void *)get_finalizer(e, iterator_class);
    if (!destroy) return;
    jlong it = make_iterator(e, iterator_class, path);
    if (!it) return;
    struct verb verbs[MAX_VERBS];
    unsigned n = 0;
    float left = 65536, top = 65536, right = -65536, bottom = -65536;
    const int points[] = {1, 1, 2, 2, 3, 0};
    bool complete = false;
    while (n < MAX_VERBS) {
        float p[8] = {0};
        unsigned op = next_verb(it, p);
        if (op >= 6) { complete = op == 6; break; }
        struct verb *v = &verbs[n++];
        *v = (struct verb){.op = op};
        for (int i = 0; i < points[op]; i++) {
            int at = 2 * (i + (op != 0));
            float x = p[at] * key.sx, y = p[at+1] * key.sy;
            if (!(x >= -65535 && x <= 65535 && y >= -65535 && y <= 65535)) goto done;
            if (x < left) left = x;
            if (x > right) right = x;
            if (y < top) top = y;
            if (y > bottom) bottom = y;
            v->p[2*i] = x;
            v->p[2*i+1] = y;
        }
        if (op == 3) v->p[4] = p[6];
    }
    if (complete && n >= 2) {
        left = __builtin_floorf(left);
        top = __builtin_floorf(top);
        float width = __builtin_ceilf(right) - left, height = __builtin_ceilf(bottom) - top;
        if (width < 1 || width > 1024 || height < 1 || height > 1024) goto done;
        for (unsigned i = 0; i < n; i++)
            for (int j = 0; j < points[verbs[i].op]; j++) {
                verbs[i].p[2*j] -= left;
                verbs[i].p[2*j+1] -= top;
            }
        struct shape shape = {PATH, width, height, .count = n, .fill = key.fill};
        submit(e, key, shape, verbs, left / key.sx, top / key.sy);
    }
done:
    destroy(it);
}

static void draw_path(CANVAS, jlong path, jlong paint)
{
    float m[16];
    if (path && generation && fill_type && make_iterator && get_finalizer && next_verb &&
        eligible(c, paint, m) && m[2] == __builtin_floorf(m[2]) && m[5] == __builtin_floorf(m[5])) {
        struct key key = {generation(path), fill_type(path), m[0], m[4], 0, 0};
        if (key.generation && key.fill <= 1) {
            struct entry *slot = lookup(key);
            if (!slot) record(e, path, key);
            if (materialize(e, slot)) {
                float w = slot->shape.width, h = slot->shape.height;
                blit(e, cls, c, slot->ptr, 0, 0, w, h, slot->left, slot->top,
                     slot->left + w / key.sx, slot->top + h / key.sy, paint, 0, 0);
                return;
            }
        }
    }
    path_draw(e, cls, c, path, paint);
}

// Intercept only the graphics registration on the calling Zygote thread.
// Keep all other JNI calls intact. FastNative includes the JNI arguments,
// CriticalNative (the three queries) takes only the primitive arguments.
static const struct JNINativeInterface_ *prior;
static jclass base_canvas, canvas_class, paint_class, path_class;
static jint JNICALL install(JNIEnv *e, jclass cls, const JNINativeMethod *methods, jint n)
{
    JNINativeMethod copy[96];
    if (n < 0 || n > 96) return prior->RegisterNatives(e, cls, methods, n);
    memcpy(copy, methods, n * sizeof(*copy));
#define MATCH(name_, sig) (!strcmp(m->name,name_) && !strcmp(m->signature,sig))
    if ((*e)->IsSameObject(e, cls, base_canvas)) {
        for (int i = 0; i < n; i++) {
            JNINativeMethod *m = &copy[i];
            if (MATCH("nDrawPath", "(JJJ)V")) { path_draw = m->fnPtr; m->fnPtr = draw_path; }
            if (MATCH("nDrawCircle", "(JFFFJ)V")) { circle = m->fnPtr; m->fnPtr = draw_circle; }
            if (MATCH("nDrawOval", "(JFFFFJ)V")) { oval = m->fnPtr; m->fnPtr = draw_oval; }
            if (MATCH("nDrawRoundRect", "(JFFFFFFJ)V")) { round_rect = m->fnPtr; m->fnPtr = draw_round_rect; }
            if (MATCH("nDrawBitmap", "(JJFFFFFFFFJII)V")) blit = m->fnPtr;
        }
    } else if ((*e)->IsSameObject(e, cls, canvas_class)) {
        for (const JNINativeMethod *m = methods; m < methods + n; m++)
            if (MATCH("nGetMatrix", "(JJ)V")) matrix = m->fnPtr;
    } else if ((*e)->IsSameObject(e, cls, path_class)) {
        for (const JNINativeMethod *m = methods; m < methods + n; m++) {
            if (MATCH("nGetGenerationID", "(J)I")) generation = m->fnPtr;
            if (MATCH("nGetFillType", "(J)I")) fill_type = m->fnPtr;
        }
    } else if ((*e)->IsSameObject(e, cls, iterator_class)) {
        for (const JNINativeMethod *m = methods; m < methods + n; m++) {
            if (MATCH("nCreate", "(J)J")) make_iterator = m->fnPtr;
            if (MATCH("nGetFinalizer", "()J")) get_finalizer = m->fnPtr;
            if (MATCH("nNext", "(JJ)I")) next_verb = m->fnPtr;
        }
    } else if ((*e)->IsSameObject(e, cls, paint_class)) {
        for (const JNINativeMethod *m = methods; m < methods + n; m++) {
            if (MATCH("nGetFlags", "(J)I")) flags = m->fnPtr;
            if (MATCH("nGetStyle", "(J)I")) style = m->fnPtr;
        }
    }
    return prior->RegisterNatives(e, cls, copy, n);
}

int register_android_graphics_classes(JNIEnv *e)
{
    __typeof__(&register_android_graphics_classes) original = dlsym(RTLD_NEXT, "register_android_graphics_classes");
    base_canvas = (*e)->FindClass(e, "android/graphics/BaseCanvas");
    canvas_class = (*e)->FindClass(e, "android/graphics/Canvas");
    paint_class = (*e)->FindClass(e, "android/graphics/Paint");
    path_class = (*e)->FindClass(e, "android/graphics/Path");
    iterator_class = (*e)->NewGlobalRef(e, (*e)->FindClass(e, "android/graphics/PathIterator"));
    prior = *e;
    struct JNINativeInterface_ table = *prior;
    table.RegisterNatives = install;
    *e = &table;
    int rc = original(e);
    *e = prior;
    (*e)->DeleteLocalRef(e, base_canvas);
    (*e)->DeleteLocalRef(e, canvas_class);
    (*e)->DeleteLocalRef(e, paint_class);
    (*e)->DeleteLocalRef(e, path_class);
    return rc;
}
