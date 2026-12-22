using System.Runtime.InteropServices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host;

/// <summary>
/// The pages of a guest's memory that a machine resumed from a snapshot writes soon after it resumes, written first
/// by a thread of their own (<see cref="SnapshotMemory.WrittenPages"/>), and which pages a process has written
/// (<see cref="Written"/>).
/// </summary>
/// <remarks>
/// <para>
/// A page of the guest's memory has no frame of its own until it is first written: the system gives it one at that
/// write, a copy of the snapshot's page where the snapshot is mapped (Linux) and a page of zeros elsewhere, one fault
/// at a time on the thread of the guest's task that wrote it. A container's machine writes some 2,200 pages between
/// its resume and its command's end, each fault a microsecond and a half on a Linux VM, and almost all of them on
/// the guest's one CPU, which does nothing else meanwhile; and it writes the same pages every time, as the kernel
/// that resumes from one snapshot does the same things. Written by another thread while the guest runs, they are
/// there when the guest comes to them.
/// </para>
/// <para>
/// On macOS the restore copies the snapshot into the memory (it maps nothing), so the guest finds the snapshot's pages
/// there and waits only for those the snapshot does not have: a few hundred pages of 16 KiB in a container's start,
/// which the writer has written in 0.2 ms, before the guest is entered. That gains nothing that shows, and asking the
/// system which pages were touched (<c>mincore</c>) takes 6.5 ms for a container's 1 GiB at each step of a record, so
/// no list is recorded there (<see cref="Written"/>; docs/containers.md, The pages a resumed machine writes).
/// </para>
/// <para>
/// A page is written by an atomic OR of zero into its first word: a write, which gives the page its frame as the
/// guest's first write would, and changes nothing that the guest writes meanwhile. It is not asked of the system for
/// a range (<c>madvise</c> with <c>MADV_POPULATE_WRITE</c>): that holds the address space's lock while it goes, and
/// whatever changes the address space meanwhile (a thread's stack, the CPU engine's tables) waits for it, and the
/// guest's faults for that, which made the guest's first milliseconds slower than without it. A fault of the
/// writer's own takes only its mapping's lock, as the guest's own fault does (Linux 6.4 on).
/// </para>
/// </remarks>
internal sealed unsafe class MemoryPages : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stopping;

    private MemoryPages(nint memory, ulong size, int[] pages)
    {
        _thread = new Thread(() => Write(memory, size, pages)) { IsBackground = true, Name = "Rulidot pages ahead" };
        _thread.Start();
    }

    /// <summary>
    /// Starts writing <paramref name="pages"/> of <paramref name="memory"/> (page numbers, in pages of
    /// <see cref="Environment.SystemPageSize"/>, in the order to write them) on a thread of their own; null when there
    /// are none. Pages past the memory's end are passed over. <see cref="Dispose"/> stops it, and is to be called
    /// before the memory is freed.
    /// </summary>
    public static MemoryPages? WriteAhead(LinearMemory memory, ReadOnlyMemory<int> pages)
        => pages.IsEmpty ? null : new MemoryPages((nint)memory.Pointer, memory.Size, pages.ToArray());

    private void Write(nint memory, ulong size, int[] pages)
    {
        long started = StartTrace.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        ulong pageSize = (ulong)Environment.SystemPageSize;
        foreach (int page in pages)
        {
            if (_stopping) return;
            ulong offset = (ulong)page * pageSize;
            if (page < 0 || offset + sizeof(int) > size) continue;
            Interlocked.Or(ref *(int*)(memory + (nint)offset), 0);
        }
        if (StartTrace.Enabled)
            StartTrace.Mark($"pages: {pages.Length} written ahead in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms");
    }

    /// <summary>Waits for all of the pages to be written (for tests).</summary>
    internal void Join() => _thread.Join();

    /// <summary>Stops the writing and waits for its thread: none of the memory is touched afterwards.</summary>
    public void Dispose()
    {
        _stopping = true;
        _thread.Join();
    }

    /// <summary>
    /// The pages of <paramref name="memory"/> that this process has written (page numbers, in pages of
    /// <see cref="Environment.SystemPageSize"/>, in order): a page present, of this process alone and not a page of a
    /// file, by <c>/proc/self/pagemap</c>, but those that <paramref name="restored"/> tells were put there by the
    /// restore itself (a restore that copied the snapshot, <see cref="SnapshotMemory.IsRestoredPage"/>). A page of a
    /// snapshot that is mapped is a file's until it is written, which makes it a copy of its own; a page that was only
    /// read is the system's one page of zeros. Null where the system does not tell (other than Linux, or the file
    /// cannot be read).
    /// </summary>
    public static int[]? Written(LinearMemory memory, Predicate<int>? restored = null)
    {
        if (!OperatingSystem.IsLinux()) return null;
        // Of each page's 64-bit entry: bit 63, present; bit 61, a page of a file or shared memory; bit 56, mapped by
        // this process alone (which the page of zeros that a read of an untouched page maps is not)
        const long FilePage = 1L << 61, Exclusive = 1L << 56;
        long pageSize = Environment.SystemPageSize;
        long first = (long)memory.Pointer / pageSize, count = (long)memory.Size / pageSize;
        var written = new List<int>();
        try
        {
            using var pagemap = File.OpenHandle("/proc/self/pagemap");
            var entries = new long[65536];
            var bytes = MemoryMarshal.AsBytes(entries.AsSpan());
            for (long from = 0; from < count; from += entries.Length)
            {
                int n = (int)Math.Min(entries.Length, count - from);
                int read = RandomAccess.Read(pagemap, bytes[..(n * sizeof(long))], (first + from) * sizeof(long)) / sizeof(long);
                for (int k = 0; k < read; k++)
                {
                    long entry = entries[k];
                    if (entry < 0 && (entry & (FilePage | Exclusive)) == Exclusive && restored?.Invoke((int)(from + k)) != true)
                        written.Add((int)(from + k));
                }
                if (read < n) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return [.. written];
    }
}
