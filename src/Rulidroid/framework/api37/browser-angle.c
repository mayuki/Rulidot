// Android 17 r06. Probe the guest's actual GLES driver before Zygote starts.
// Only preload the GraphicsEnv overrides in Zygote if the probe failed.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdbool.h>
#include <string.h>
#include <unistd.h>

extern const char *getprogname(void);

// Run in a disposable bionic process. Do not initialize EGL in Zygote or
// inherit an open DRM device in its children. Resolve imports at runtime
// so the fallback can load even when no graphics libraries are mapped.
#define LOAD(lib, result, name, ...) \
    result (*name)(__VA_ARGS__) = dlsym(lib, #name); \
    if (!name) return

__attribute__((constructor)) static void probe(int argc, char **argv)
{
    // The bionic linker supplies argv before libc has initialized getenv.
    if (argc != 2 || strcmp(argv[1], "--rulidroid-chromium-probe")) return;
    void *egl = dlopen("libEGL.so", RTLD_NOW);
    void *gl = dlopen("libGLESv2.so", RTLD_NOW);
    if (!egl || !gl) return;
    LOAD(egl, void *, eglGetDisplay, void *);
    LOAD(egl, unsigned, eglInitialize, void *, int *, int *);
    LOAD(egl, unsigned, eglChooseConfig, void *, const int *, void **, int, int *);
    LOAD(egl, void *, eglCreateContext, void *, void *, void *, const int *);
    LOAD(egl, unsigned, eglMakeCurrent, void *, void *, void *, void *);
    LOAD(egl, unsigned, eglDestroyContext, void *, void *);
    LOAD(egl, unsigned, eglTerminate, void *);
    LOAD(gl, const char *, glGetString, unsigned);
    LOAD(gl, void, glGetInternalformativ, unsigned, unsigned, unsigned, int, int *);
    LOAD(gl, unsigned, glGetError, void);

    // EGL_RENDERABLE_TYPE = ES3, EGL_SURFACE_TYPE = PBUFFER_BIT.
    const int config_attrs[] = { 0x3040, 0x40, 0x3033, 1, 0x3038 };
    const int context_attrs[] = { 0x3098, 3, 0x3038 };
    void *display = eglGetDisplay(NULL), *config, *context = NULL;
    int count = 0;
    if (!display || !eglInitialize(display, NULL, NULL)) return;
    if (eglChooseConfig(display, config_attrs, &config, 1, &count) && count)
        context = eglCreateContext(display, config, NULL, context_attrs);
    if (context && eglMakeCurrent(display, NULL, NULL, context)) {
        // Chromium's ANGLE requires at least 4 samples for each required
        // non-integer ES3 renderbuffer format. GL_MAX_SAMPLES can overstate
        // support. GL_SAMPLES lists the largest supported count first.
        const unsigned formats[] = {
            0x8229, 0x822b, 0x8051, 0x8058, 0x8059, 0x8c43, // R8 through SRGB8_ALPHA8
            0x8056, 0x8057, 0x8d62,                         // RGBA4, RGB5_A1, RGB565
            0x81a5, 0x81a6, 0x88f0, 0x8cac, 0x8cad, 0x8d48 // depth and stencil
        };
        const char *renderer = glGetString(0x1f01); // GL_RENDERER
        bool supported = renderer && strstr(renderer, "virgl");
        for (unsigned i = 0; supported && i < sizeof(formats) / sizeof(*formats); ++i) {
            int samples = 0;
            glGetInternalformativ(0x8d41, formats[i], 0x80a9, 1, &samples);
            supported = samples >= 4 && !glGetError();
        }
        if (supported) write(STDOUT_FILENO, "virgl\n", 6);
        eglMakeCurrent(display, NULL, NULL, NULL);
    }
    if (context) eglDestroyContext(display, context);
    eglTerminate(display);
}

static bool chromium(void)
{
    static const char chrome[] = "org.chromium.chrome";
    const char *name = getprogname();
    return name && !strncmp(name, chrome, sizeof(chrome) - 1) &&
           (!name[sizeof(chrome) - 1] || name[sizeof(chrome) - 1] == ':');
}

bool _ZN7android11GraphicsEnv14shouldUseAngleEv(void *env)
{
    if (chromium()) return true;
    bool (*next)(void *) = dlsym(RTLD_NEXT, __func__);
    return next && next(env);
}

bool _ZN7android11GraphicsEnv20shouldUseSystemAngleEv(void *env)
{
    if (chromium()) return true;
    bool (*next)(void *) = dlsym(RTLD_NEXT, __func__);
    return next && next(env);
}
