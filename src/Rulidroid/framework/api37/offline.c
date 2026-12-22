// API 37 has no kernel packet accounting in this VM. Share the in-process
// maps but use Android 17's changed stats return types and event listener.
#define RULIDROID_ENTRY_STATS
#include "../api34/offline.c"

#include <sys/eventfd.h>
#include <unistd.h>

// EthernetTracker examines netlink events during boot, before EthernetAgent
// registers the existing link. Only eth0 has a backing device in this guest.
jstring Java_android_net_connectivity_com_android_net_module_util_ServiceConnectivityJni_getDriverNameForInterface(
    JNIEnv *env, jclass cls, jstring iface)
{
    if (!iface) return NULL;
    const char *name = (*env)->GetStringUTFChars(env, iface, NULL);
    if (!name) return NULL;
    int ethernet = !strcmp(name, "eth0");
    (*env)->ReleaseStringUTFChars(env, iface, name);
    if (!ethernet) return NULL;
    char path[256];
    ssize_t n = readlink("/sys/class/net/eth0/device/driver", path, sizeof(path));
    if (n <= 0 || (size_t)n >= sizeof(path)) return NULL;
    path[n] = 0;
    const char *driver = strrchr(path, '/');
    return (*env)->NewStringUTF(env, driver ? driver + 1 : path);
}

// The offline guest has no local-network event producer. The listener
// needs a pollable, idle descriptor, never a permanently readable /dev/null.
#define LOCAL(name) Java_android_net_connectivity_com_android_server_connectivity_LocalNetEventListener_##name

jobject LOCAL(nativeGetLocalNetAccessRingbufFd)(JNIEnv *env, jclass cls)
{
    jclass type = (*env)->FindClass(env, "java/io/FileDescriptor");
    if (!type) return NULL;
    jmethodID ctor = (*env)->GetMethodID(env, type, "<init>", "()V");
    if (!ctor) return NULL;
    jfieldID number = (*env)->GetFieldID(env, type, "descriptor", "I");
    if (!number) return NULL;
    jobject result = (*env)->NewObject(env, type, ctor);
    if (!result) return NULL;
    int fd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
    if (fd < 0) { fail(env, EMFILE); return NULL; }
    (*env)->SetIntField(env, result, number, fd);
    return result;
}

jintArray LOCAL(nativeConsumeAllLocalNetAccessEvents)(JNIEnv *env, jclass cls)
{
    return (*env)->NewIntArray(env, 0);
}

jboolean Java_android_net_connectivity_com_android_net_module_util_TcUtils_isBpfProgramUsable(
    JNIEnv *env, jclass cls, jstring program) { return JNI_FALSE; }

// ConnectivityService dumps the ID at each cgroup hook. No BPF program
// is attached by this guest (see attachProgramToCgroup).
jint UTILS(getProgramIdFromCgroup)(JNIEnv *env, jclass cls, jint type, jstring path) { return 0; }

void Java_android_net_connectivity_com_android_server_connectivity_BpfEventPoller_nativeInitLoopbackEventConsumer(
    JNIEnv *env, jclass cls) {}

void STATS(nativeRegisterIface)(JNIEnv *env, jclass cls, jstring iface) {}

static jobject empty_stats(JNIEnv *env)
{
    jclass entry = (*env)->FindClass(env, "android/net/NetworkStats$Entry");
    if (!entry) return NULL;
    jmethodID ctor = (*env)->GetMethodID(env, entry, "<init>", "()V");
    return ctor ? (*env)->NewObject(env, entry, ctor) : NULL;
}
jobject STATS(nativeGetIfaceStat)(JNIEnv *env, jclass cls, jstring iface) { return empty_stats(env); }
jobject STATS(nativeGetTotalStat)(JNIEnv *env, jclass cls) { return empty_stats(env); }
jobject STATS(nativeGetUidStat)(JNIEnv *env, jclass cls, jint uid) { return empty_stats(env); }
jint MAP(nativeSynchronizeKernelRCU)(JNIEnv *env, jclass cls) { return 0; }
