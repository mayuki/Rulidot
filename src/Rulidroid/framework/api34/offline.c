// API 34, offline guest only. JNI entry points used by service-connectivity.
// No packets, kernel programs or hardware counters. BpfMap objects retain
// their configuration for the life of this system_server process.
#include <errno.h>
#include <fcntl.h>
#include <jni.h>
#include <pthread.h>
#include <stdint.h>
#include <string.h>
#include <unistd.h>

#define MAP(name) Java_android_net_connectivity_com_android_net_module_util_BpfMap_##name
#define UTILS(name) Java_android_net_connectivity_com_android_net_module_util_BpfUtils_native_1##name
#define MAPS(name) Java_android_net_connectivity_com_android_server_BpfNetMaps_native_1##name
#define FACTORY(name) Java_android_net_connectivity_com_android_server_net_NetworkStatsFactory_##name
#define STATS(name) Java_android_net_connectivity_com_android_server_net_NetworkStatsService_##name

// BpfMap.cachedBpfFdGet holds one ParcelFileDescriptor per map. Give it a
// real, independently closable descriptor and use it as the table ID.
// UidPermissionChunk in Android 17 contains 128 64-bit words.
enum { CAPACITY = 1024, MAX_KEY = 64, MAX_BYTES = 128 * 8 };
struct entry {
    int fd;
    int key_size, value_size;
    jbyte key[MAX_KEY], value[MAX_BYTES];
};
static struct entry entries[CAPACITY];
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;

static void fail(JNIEnv *env, int error)
{
    jclass cls = (*env)->FindClass(env, "android/system/ErrnoException");
    if (!cls) return;
    jmethodID ctor = (*env)->GetMethodID(env, cls, "<init>", "(Ljava/lang/String;I)V");
    if (!ctor) return;
    jstring op = (*env)->NewStringUTF(env, "offline map");
    if (!op) return;
    jthrowable ex = (*env)->NewObject(env, cls, ctor, op, error);
    if (ex) (*env)->Throw(env, ex);
}

enum operation { FIND, NEXT, DELETE, WRITE };

static jboolean operate(JNIEnv *env, enum operation op, int fd, jbyteArray key, jbyteArray value, int flags)
{
    int k = key ? (*env)->GetArrayLength(env, key) : 0;
    int v = value ? (*env)->GetArrayLength(env, value) : 0;
    if ((!k && op != NEXT) || k > MAX_KEY || (!v && op != DELETE) || v > MAX_BYTES) {
        fail(env, EINVAL);
        return JNI_FALSE;
    }
    jbyte bytes[MAX_KEY], payload[MAX_BYTES];
    if (k) (*env)->GetByteArrayRegion(env, key, 0, k, bytes);
    if (op == WRITE) (*env)->GetByteArrayRegion(env, value, 0, v, payload);
    if ((*env)->ExceptionCheck(env)) return JNI_FALSE;

    int error = 0;
    pthread_mutex_lock(&lock);
    struct entry *match = NULL, *empty = NULL;
    for (struct entry *e = entries; e < entries + CAPACITY; ++e) {
        if (!e->key_size) empty = e;
        else if (e->fd == fd && e->key_size == k && !memcmp(e->key, bytes, k)) {
            match = e;
            break;
        }
    }
    if (op == NEXT) {
        // Like BPF_MAP_GET_NEXT_KEY, a missing key starts a new iteration.
        struct entry *e = match ? match + 1 : entries;
        while (e < entries + CAPACITY && (!e->key_size || e->fd != fd)) e++;
        match = e < entries + CAPACITY ? e : NULL;
        if (match && match->key_size != v) error = EINVAL;
        if (match && !error) memcpy(payload, match->key, v);
    } else if (op == WRITE) {
        if (flags < 0 || flags > 2) error = EINVAL;
        else if (match && flags == 1) error = EEXIST;
        else if (!match && flags == 2) error = ENOENT;
        else if (!match && !empty) error = ENOSPC;
        else {
            if (!match) match = empty;
            match->fd = fd;
            match->key_size = k;
            match->value_size = v;
            memcpy(match->key, bytes, k);
            memcpy(match->value, payload, v);
        }
    } else if (match && op == DELETE) {
        match->key_size = 0;
    } else if (match) {
        if (match->value_size != v) error = EINVAL;
        else memcpy(payload, match->value, v);
    }
    pthread_mutex_unlock(&lock);
    if (error) fail(env, error);
    else if (match && (op == FIND || op == NEXT))
        (*env)->SetByteArrayRegion(env, value, 0, v, payload);
    return match && !error;
}

jint MAP(nativeBpfFdGet)(JNIEnv *env, jclass cls, jstring path, jint mode, jint key, jint value)
{
    // Unlike hash maps, the BPF arrays used by NetworkStack have readable
    // zero values before the first write, including in a newly forked process.
    const char *name = (*env)->GetStringUTFChars(env, path, NULL);
    if (!name) return -1;
    int slots = 0, width = 0;
    if (!strcmp(name, "/sys/fs/bpf/netd_shared/map_netd_configuration_map")) { slots = 2; width = 4; }
    if (!strcmp(name, "/sys/fs/bpf/netd_shared/map_netd_data_saver_enabled_map")) { slots = 1; width = 1; }
    (*env)->ReleaseStringUTFChars(env, path, name);
    int fd = open("/dev/null", O_RDONLY | O_CLOEXEC);
    if (fd < 0) { fail(env, EMFILE); return -1; }
    if (slots) {
        jbyteArray index = (*env)->NewByteArray(env, 4);
        if (!index) goto failed;
        jbyteArray zero = (*env)->NewByteArray(env, width);
        if (!zero) goto failed;
        for (jbyte i = 0; i < slots; i++) {
            (*env)->SetByteArrayRegion(env, index, 0, 1, &i);
            if (!operate(env, WRITE, fd, index, zero, 0)) goto failed;
        }
    }
    return fd;
failed:
    close(fd);
    return -1;
}

jboolean MAP(nativeFindMapEntry)(JNIEnv *env, jclass cls, jint fd, jbyteArray key, jbyteArray value)
{
    return operate(env, FIND, fd, key, value, 0);
}

jboolean MAP(nativeGetNextMapKey)(JNIEnv *env, jclass cls, jint fd, jbyteArray key, jbyteArray next)
{
    return operate(env, NEXT, fd, key, next, 0);
}

jboolean MAP(nativeDeleteMapEntry)(JNIEnv *env, jclass cls, jint fd, jbyteArray key)
{
    return operate(env, DELETE, fd, key, NULL, 0);
}

void MAP(nativeWriteToMapEntry)(JNIEnv *env, jclass cls, jint fd, jbyteArray key, jbyteArray value, jint flags)
{
    operate(env, WRITE, fd, key, value, flags);
}

// The VM has no network device. No BPF hooks are installed or enforced.
jboolean UTILS(attachProgramToCgroup)(JNIEnv *env, jclass cls, jint type, jstring path, jstring program, jint flags)
{
    return JNI_FALSE;
}
void MAPS(init)(JNIEnv *env, jclass cls, jboolean use_java) {}
jint MAPS(synchronizeKernelRCU)(JNIEnv *env, jclass cls) { return 0; }
jint MAPS(swapActiveStatsMap)(JNIEnv *env, jclass cls) { return 0; }

void STATS(nativeInitNetworkTracing)(JNIEnv *env, jclass cls) {}
#if !defined(RULIDROID_ENTRY_STATS)
jlong STATS(nativeGetIfaceStat)(JNIEnv *env, jclass cls, jstring iface, jint type) { return 0; }
jlong STATS(nativeGetTotalStat)(JNIEnv *env, jclass cls, jint type) { return 0; }
jlong STATS(nativeGetUidStat)(JNIEnv *env, jclass cls, jint uid, jint type) { return 0; }
#endif
jint FACTORY(nativeReadNetworkStatsDetail)(JNIEnv *env, jclass cls, jobject stats) { return 0; }
jint FACTORY(nativeReadNetworkStatsDev)(JNIEnv *env, jclass cls, jobject stats) { return 0; }
