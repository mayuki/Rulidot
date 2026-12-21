// Android 17 arm64 legacy HAL. Delegate device setup, stream negotiation
// and silent fallback to the SDK primary HAL. Only the speaker stream
// writes to the guest's kwsnd card. No microphone or telephony forwarding.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/soundcard.h>
#include <pthread.h>
#include <stdatomic.h>
#include <time.h>
#include <stdint.h>
#include <sys/ioctl.h>
#include <unistd.h>

// LP64 prefixes from hardware/{hardware,audio}.h in the pinned SDK.
struct device;
struct module;
struct methods {
    int (*open)(const struct module *, const char *, struct device **);
};
struct module {
    uint32_t tag;
    uint16_t version, api;
    const char *id, *name, *author;
    struct methods *methods;
    void *dso;
    uint64_t reserved[25];
};
struct stream {
    uint32_t (*rate)(const struct stream *);
    void *set_rate;
    size_t (*buffer_size)(const struct stream *);
    uint32_t (*channels)(const struct stream *);
    uint32_t (*format)(const struct stream *);
    void *set_format;
    int (*standby)(struct stream *);
    void *dump, *get_device, *set_device, *set_parameters, *get_parameters;
    void *add_effect, *remove_effect;
    uint32_t (*latency)(const struct stream *);
    void *volume;
    ssize_t (*write)(struct stream *, const void *, size_t);
    void *render_position, *next_write_timestamp, *set_callback, *pause, *resume, *drain, *flush;
    int (*position)(const struct stream *, uint64_t *, struct timespec *);
};
struct device {
    uint32_t tag, version;
    struct module *module;
    uint64_t reserved[12];
    void *close;
    void *supported, *init, *voice_volume, *set_volume, *get_volume, *mode;
    void *set_mute, *get_mute, *set_parameters, *get_parameters, *input_size;
    int (*open_output)(struct device *, int, uint32_t, uint32_t, void *, struct stream **, const char *);
    void (*close_output)(struct device *, struct stream *);
};

static struct module *primary;
static __typeof__(((struct device *)0)->open_output) open_output;
static __typeof__(((struct device *)0)->close_output) close_output;
static struct stream original;
static _Atomic(struct stream *) speaker;
enum { STANDBY = -1, UNAVAILABLE = -2 };
static int dsp = STANDBY;
// Publish the pair together. A standby closes the card, but Android's
// presentation counter spans the whole lifetime of the output stream.
static pthread_mutex_t position_lock = PTHREAD_MUTEX_INITIALIZER;
static uint64_t written, presented;
static struct timespec at;
extern int *__errno(void); // bionic

static int configure(int fd, unsigned long request, int value)
{
    int actual = value;
    return ioctl(fd, request, &actual) == 0 && actual == value;
}

static int open_card(void)
{
    int fd = open("/dev/dsp", O_WRONLY | O_CLOEXEC | O_NONBLOCK);
    if (fd < 0) return UNAVAILABLE;
    // Twelve 1 KiB fragments, about 64 ms at 48 kHz in stereo.
    int fragments = (12 << 16) | 10;
    if (ioctl(fd, SNDCTL_DSP_SETFRAGMENT, &fragments) ||
        !configure(fd, SNDCTL_DSP_SETFMT, AFMT_S16_LE) ||
        !configure(fd, SNDCTL_DSP_CHANNELS, 2) ||
        !configure(fd, SNDCTL_DSP_SPEED, 48000) ||
        fcntl(fd, F_SETFL, 0) < 0) {
        close(fd);
        return UNAVAILABLE;
    }
    // Give the host time to open the device and absorb timer jitter.
    static const char silence[4096];
    write(fd, silence, sizeof(silence));
    return fd;
}

static ssize_t play(struct stream *stream, const void *buffer, size_t bytes)
{
    if (dsp == STANDBY) dsp = open_card();
    // The card clocks playback. A second timer (the SDK's silent
    // implementation) would let the two clocks drift and lose frames.
    size_t offset = 0;
    while (dsp >= 0 && offset < bytes) {
        ssize_t n = write(dsp, (const char *)buffer + offset, bytes - offset);
        if (n < 0 && *__errno() == EINTR) continue;
        if (n <= 0) {
            close(dsp);
            dsp = UNAVAILABLE;
            break;
        }
        offset += n;
    }
    // GETODELAY includes the priming silence. Never count those frames
    // as app audio or move backwards when the output queue grows.
    written += bytes / 4;
    int delay;
    if (dsp >= 0 && ioctl(dsp, SNDCTL_DSP_GETODELAY, &delay) == 0 && delay >= 0) {
        pthread_mutex_lock(&position_lock);
        if (written > presented + delay / 4) {
            presented = written - delay / 4;
            clock_gettime(CLOCK_MONOTONIC, &at);
        }
        pthread_mutex_unlock(&position_lock);
    }
    return offset == bytes ? (ssize_t)bytes : original.write(stream, buffer, bytes);
}

static int position(const struct stream *stream, uint64_t *frames, struct timespec *timestamp)
{
    pthread_mutex_lock(&position_lock);
    *frames = presented;
    *timestamp = at;
    pthread_mutex_unlock(&position_lock);
    return *frames ? 0 : -ENODATA;
}

static int idle(struct stream *stream)
{
    if (dsp >= 0) close(dsp);
    dsp = STANDBY;
    return original.standby(stream);
}

// Match AudioFlinger's 20 ms normal mix period. With the SDK's 10 ms
// buffers the extra fast mixer can lose a period at the end of a clip.
static size_t buffer_size(const struct stream *stream)
{
    return 960 * 4;
}

// Report the playback buffer instead of the default driver's 10 ms
// sleep. AudioTrack uses this delay when draining the end of a clip.
static uint32_t latency(const struct stream *stream)
{
    return 64;
}

static int start_output(struct device *device, int handle, uint32_t devices, uint32_t flags,
                        void *config, struct stream **out, const char *address)
{
    int rc = open_output(device, handle, devices, flags, config, out, address);
    if (rc || devices != 2) return rc; // AUDIO_DEVICE_OUT_SPEAKER
    struct stream *s = *out;
    struct stream *empty = NULL;
    // AUDIO_FORMAT_PCM_16_BIT, AUDIO_CHANNEL_OUT_STEREO
    if (s->format(s) == 1 && s->rate(s) == 48000 && s->channels(s) == 3 &&
        atomic_compare_exchange_strong(&speaker, &empty, s)) {
        original = *s;
        written = presented = 0;
        s->buffer_size = buffer_size;
        s->latency = latency;
        s->position = position;
        s->write = play;
        s->standby = idle;
    }
    return 0;
}

static void stop_output(struct device *dev, struct stream *s)
{
    if (s == atomic_load(&speaker)) {
        idle(s);
        *s = original;
        atomic_store(&speaker, NULL);
    }
    close_output(dev, s);
}

static int open_device(const struct module *module, const char *id, struct device **out)
{
    if (!primary) return -ENODEV;
    int rc = primary->methods->open(primary, id, out);
    if (rc) return rc;
    struct device *dev = *out;
    open_output = dev->open_output;
    close_output = dev->close_output;
    dev->open_output = start_output;
    dev->close_output = stop_output;
    return 0;
}

static struct methods methods = {open_device};
struct module HMI = {.id = "audio", .methods = &methods};
__attribute__((constructor)) static void load_primary(void)
{
    void *lib = dlopen("/vendor/lib64/hw/audio.primary.default.so", RTLD_NOW | RTLD_LOCAL);
    if (lib) primary = dlsym(lib, "HMI");
    if (!primary) return;
    HMI = *primary;
    HMI.methods = &methods;
}
