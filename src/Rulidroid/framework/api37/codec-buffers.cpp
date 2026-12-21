// The pinned Android 17 arm64 libcodec2_vndk uses this libc++ v1 overload
// of BufferAllocator::Alloc. Both clients and mediaswcodec allocate linear
// blocks. They exchange real dma-buf FDs and map/sync them through the SDK.
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/udmabuf.h>
#include <stdint.h>
#include <string>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>

extern "C" int *__errno(); // bionic, not the build sysroot's errno macro

#define ALLOC "_ZN15BufferAllocator5AllocERKNSt3__112basic_stringIcNS0_11char_traitsIcEENS0_9allocatorIcEEEEmj"
int allocate(void *, const std::string &, size_t, unsigned) __asm__(ALLOC);

int allocate(void *allocator, const std::string &heap, size_t size, unsigned flags)
{
    // Only replace the ordinary CPU-accessible system heap. Leave special
    // heaps and requests with allocation flags to the original library.
    if (flags || heap != "system") {
        auto next = reinterpret_cast<decltype(&allocate)>(dlsym(RTLD_NEXT, ALLOC));
        return next ? next(allocator, heap, size, flags) : -ENOSYS;
    }

    // The bundled kernel has UDMABUF and 4 KiB pages, but no DMA_HEAP.
    constexpr size_t mask = 4095;
    if (!size || size > INT64_MAX - mask) return -EINVAL;
    size_t length = (size + mask) & ~mask;
    int dev = open("/dev/udmabuf", O_RDONLY | O_CLOEXEC);
    if (dev < 0) return -*__errno();
    int fd = memfd_create("codec", MFD_ALLOW_SEALING | MFD_CLOEXEC);
    int result = -1;
    if (fd >= 0 && ftruncate(fd, length) == 0 &&
        fcntl(fd, F_ADD_SEALS, F_SEAL_SHRINK | F_SEAL_GROW) == 0) {
        udmabuf_create request = {static_cast<uint32_t>(fd), UDMABUF_FLAGS_CLOEXEC, 0, length};
        result = ioctl(dev, UDMABUF_CREATE, &request);
    }
    if (result < 0) result = -*__errno();
    if (fd >= 0) close(fd);
    close(dev);
    return result;
}
