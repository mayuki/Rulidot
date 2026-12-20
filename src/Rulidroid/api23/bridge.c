// For the API 23 arm64 system image only. Loaded by bionic in the guest.
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <unistd.h>

// ART uses this part of libcutils' ashmem API to allocate anonymous mappings.
// No support for ashmem pinning, purging or protection ioctls.
int ashmem_create_region(const char *name, size_t size)
{
    int fd = syscall(__NR_memfd_create, name, 1 /* MFD_CLOEXEC */);
    if (fd >= 0 && ftruncate(fd, size) < 0) {
        close(fd);
        return -1;
    }
    return fd;
}

// Private bionic interfaces normally used by Android init.
extern int __system_property_area_init(void);
extern int __system_property_add(const char *, unsigned, const char *, unsigned);

static int load_properties(void)
{
    if (__system_property_area_init() != 0)
        return -1;
    FILE *file = fopen("/system/build.prop", "r");
    if (!file)
        return -1;

    char line[512];
    while (fgets(line, sizeof(line), file)) {
        char *value = strchr(line, '=');
        if (line[0] == '#' || !value)
            continue;
        *value++ = 0;
        value[strcspn(value, "\r\n")] = 0;
        if (__system_property_add(line, strlen(line), value, strlen(value)) != 0) {
            fprintf(stderr, "Cannot add property %s\n", line);
            fclose(file);
            return -1;
        }
    }
    fclose(file);
    return 0;
}

// app_process reads properties before starting ART. Initialize them once
// in a short-lived bionic process in the dedicated Binder test guest.
__attribute__((constructor))
static void init_properties(void)
{
    if (getenv("RULIDOT_INIT_PROPERTIES") && load_properties() != 0) {
        fprintf(stderr, "Could not initialize Android properties\n");
        _exit(1);
    }
}

// dalvikvm has already initialized ART. Register the framework JNI methods
// without app_process's Binder thread pool or a Zygote.
int Java_AndroidDemo_registerFramework(void *env, void *clazz)
{
    unsetenv("LD_PRELOAD");
    if (load_properties() != 0)
        return -1;
    void *runtime = dlopen("libandroid_runtime.so", RTLD_NOW);
    if (!runtime)
        return -2;
    int (*start_reg)(void *) = dlsym(runtime, "_ZN7android14AndroidRuntime8startRegEP7_JNIEnv");
    if (!start_reg)
        return -3;
    return start_reg(env);
}
