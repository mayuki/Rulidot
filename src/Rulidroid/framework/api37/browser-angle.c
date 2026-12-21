// Android 17 r06. Chromium's own ANGLE cannot create its ES3 context on
// VirGL. Ask the SDK EGL loader to use the system ANGLE in that app only.
// Keep the user's graphics settings and other Zygote children unchanged.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdbool.h>
#include <string.h>

extern const char *getprogname(void);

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
