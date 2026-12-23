using System.Globalization;
using System.Runtime.InteropServices;

namespace Rulidot.Runtime.Execution;

/// <summary>
/// Address space from the operating system: reserved with no access first, then made readable and writable in part
/// (<see cref="LinearMemory.TryAllocateGuarded"/>). The committed part is zero-filled, page by page as it is touched.
/// </summary>
internal static unsafe partial class VirtualMemory
{
    // mmap and mprotect
    private const int ProtNone = 0, ProtRead = 1, ProtWrite = 2;
    private const int MapPrivate = 0x02;
    private const int MapAnonymousLinux = 0x20, MapNoReserveLinux = 0x4000;
    private const int MapAnonymousBsd = 0x1000; // macOS and the BSDs
    private const int MadvHugePage = 14; // Linux
    private const int MadvDontNeed = 4; // Linux: private anonymous pages read as zero again
    // VirtualAlloc and VirtualFree
    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    private const uint PageNoAccess = 0x01, PageReadWrite = 0x04;

    /// <summary>Reserves <paramref name="size"/> bytes of address space that nothing can access, or returns null.</summary>
    public static byte* Reserve(ulong size)
    {
        if (OperatingSystem.IsWindows()) return (byte*)VirtualAlloc(null, (nuint)size, MemReserve, PageNoAccess);
        int flags = MapPrivate | (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? MapAnonymousLinux | MapNoReserveLinux : MapAnonymousBsd);
        nint p = mmap(0, (nuint)size, ProtNone, flags, -1, 0);
        return p == -1 ? null : (byte*)p;
    }

    /// <summary>Makes the first <paramref name="size"/> bytes of a reservation readable and writable; false when the memory is not to be had.</summary>
    public static bool Commit(byte* address, ulong size)
        => OperatingSystem.IsWindows()
            ? VirtualAlloc(address, (nuint)size, MemCommit, PageReadWrite) != null
            : mprotect((nint)address, (nuint)size, ProtRead | ProtWrite) == 0;

    /// <summary>
    /// The size of the large pages that <see cref="PreferLargePages"/> asks for, or 0 where there are none to ask for:
    /// on Linux a transparent huge page's (<c>/sys/kernel/mm/transparent_hugepage/hpage_pmd_size</c>: 2 MiB on x64 and
    /// on arm64 with 4 KiB pages). The system gives one only to a range of that size that starts at a multiple of it.
    /// </summary>
    public static ulong LargePageSize { get; } = ReadLargePageSize();

    private static ulong ReadLargePageSize()
    {
        if (!OperatingSystem.IsLinux()) return 0;
        try
        {
            // (absent in a kernel built without transparent huge pages; 512 MiB on arm64 with 64 KiB pages)
            ReadOnlySpan<char> text = File.ReadAllText("/sys/kernel/mm/transparent_hugepage/hpage_pmd_size");
            return ulong.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong size) && ulong.IsPow2(size) && size <= 1UL << 30 ? size : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Asks the operating system to back a committed range with large pages where it can. Only Linux has such a
    /// request (transparent huge pages, which many distributions give only to memory that asks for them: "madvise" in
    /// /sys/kernel/mm/transparent_hugepage/enabled). It is advice: where it is refused, the range keeps its pages.
    /// </summary>
    public static void PreferLargePages(byte* address, ulong size)
    {
        if (OperatingSystem.IsLinux()) _ = madvise((nint)address, (nuint)size, MadvHugePage);
    }

    /// <summary>
    /// Gives the physical memory behind a committed range back to the operating system, keeping the range committed
    /// and accessible: on Linux it reads as zero afterwards (<c>madvise</c> with <c>MADV_DONTNEED</c>), on Windows its
    /// content is undefined until written (<c>DiscardVirtualMemory</c>). <paramref name="address"/> and
    /// <paramref name="size"/> are multiples of <see cref="Environment.SystemPageSize"/>. False where the system has no
    /// such call or refused: the range is then as it was.
    /// </summary>
    public static bool Discard(byte* address, ulong size)
    {
        if (size == 0) return true;
        if (OperatingSystem.IsWindows()) return DiscardVirtualMemory(address, (nuint)size) == 0;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) return madvise((nint)address, (nuint)size, MadvDontNeed) == 0;
        return false;
    }

    /// <summary>Gives a whole reservation back.</summary>
    public static void Release(byte* address, ulong size)
    {
        if (OperatingSystem.IsWindows()) VirtualFree(address, 0, MemRelease);
        else munmap((nint)address, (nuint)size);
    }

    // "libc": the runtime maps the name to the C library's real file name
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint address, nuint length, int protection, int flags, int fd, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(nint address, nuint length, int protection);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int munmap(nint address, nuint length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int madvise(nint address, nuint length, int advice);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protection);

    [LibraryImport("kernel32.dll")]
    private static partial uint DiscardVirtualMemory(void* address, nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(void* address, nuint size, uint freeType);
}
