using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Host;

/// <summary>
/// A snapshot's chunks in an anonymous file in memory (Linux: <c>memfd_create</c>), one after another as a snapshot
/// file has them from where its chunks start, so that a restore maps them into the guest's memory, private and copy
/// on write, as it maps a file's (<see cref="SnapshotMemory.RestoreInto"/>): nothing is copied when a machine
/// starts, and the machines restored from one snapshot share the pages none of them has written.
/// </summary>
/// <remarks>
/// The chunks are written to the file (<c>pwrite</c>), which gives it its pages as it grows; a mapping written to
/// would take a page fault for each page. Once they are all there (<see cref="Finish"/>) the file is mapped here,
/// shared and read-only, for what reads the chunks themselves (<see cref="SnapshotMemory.Read"/>, a restore into a
/// memory that cannot be mapped into, a snapshot written out). Its memory is the system's, not the runtime's heap:
/// the garbage collector is told of it, and the file and the view go with the last of the snapshot's references to
/// them (a machine restored from it keeps its own mapping of the pages).
/// </remarks>
internal sealed unsafe partial class SnapshotMemoryFile : IDisposable
{
    private View? _view;

    private SnapshotMemoryFile(SafeFileHandle file) => File = file;

    /// <summary>The file, for a restore to map from.</summary>
    public SafeFileHandle File { get; }

    /// <summary>The bytes written, from the file's start.</summary>
    public long Length { get; private set; }

    /// <summary>An empty file; null where there is none to be had (not Linux, or the system refuses one): the chunks then go to arrays.</summary>
    public static SnapshotMemoryFile? TryCreate()
    {
        if (!OperatingSystem.IsLinux()) return null;
        int fd;
        try
        {
            fd = memfd_create("rulidot-snapshot", MfdCloexec);
        }
        catch (EntryPointNotFoundException)
        {
            return null; // (a C library older than the call)
        }
        return fd < 0 ? null : new SnapshotMemoryFile(new SafeFileHandle(fd, ownsHandle: true));
    }

    /// <summary>Appends <paramref name="bytes"/> to the file (before <see cref="Finish"/>).</summary>
    /// <exception cref="IOException">The system took them not (no memory for the file's pages).</exception>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (_view is not null) throw new InvalidOperationException("the snapshot's file is finished");
        int fd = (int)File.DangerousGetHandle();
        fixed (byte* p = bytes)
        {
            for (int done = 0; done < bytes.Length;)
            {
                nint n = pwrite(fd, p + done, (nuint)(bytes.Length - done), Length);
                if (n <= 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    if (n < 0 && errno == EINTR) continue;
                    throw new IOException($"the snapshot's chunks could not be kept in memory (errno {errno})");
                }
                done += (int)n;
                Length += n;
            }
        }
    }

    /// <summary>The file holds all it will: it is mapped here, read-only, for its bytes to be read (<see cref="CopyTo"/>, <see cref="WriteTo"/>).</summary>
    /// <exception cref="IOException">The system refused the mapping.</exception>
    public void Finish()
    {
        if (_view is not null || Length == 0) return;
        nint p = mmap(0, (nuint)Length, ProtRead, MapShared, (int)File.DangerousGetHandle(), 0);
        if (p == -1) throw new IOException($"the snapshot's chunks could not be mapped (errno {Marshal.GetLastPInvokeError()})");
        _view = new View(p, Length);
    }

    /// <summary>Copies the bytes at <paramref name="offset"/> into <paramref name="destination"/>.</summary>
    public void CopyTo(long offset, Span<byte> destination)
    {
        var view = _view ?? throw new InvalidOperationException("the snapshot's file is not finished");
        if (offset < 0 || offset + destination.Length > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        bool added = false;
        try
        {
            view.DangerousAddRef(ref added);
            new ReadOnlySpan<byte>((byte*)view.DangerousGetHandle() + offset, destination.Length).CopyTo(destination);
        }
        finally
        {
            if (added) view.DangerousRelease();
        }
    }

    /// <summary>Writes the file's bytes to <paramref name="stream"/>, from its start.</summary>
    public void WriteTo(Stream stream)
    {
        const int Piece = 4 << 20;
        var view = _view ?? throw new InvalidOperationException("the snapshot's file is not finished");
        bool added = false;
        try
        {
            view.DangerousAddRef(ref added);
            byte* p = (byte*)view.DangerousGetHandle();
            for (long at = 0; at < Length; at += Piece)
                stream.Write(new ReadOnlySpan<byte>(p + at, (int)Math.Min(Piece, Length - at)));
        }
        finally
        {
            if (added) view.DangerousRelease();
        }
    }

    public void Dispose()
    {
        _view?.Dispose();
        File.Dispose();
    }

    // The read-only view of the file: unmapped when the last of its users is done with it
    private sealed class View : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly long _length;

        public View(nint address, long length) : base(ownsHandle: true)
        {
            SetHandle(address);
            _length = length;
            GC.AddMemoryPressure(length);
        }

        protected override bool ReleaseHandle()
        {
            _ = munmap(handle, (nuint)_length);
            GC.RemoveMemoryPressure(_length);
            return true;
        }
    }

    private const uint MfdCloexec = 1;
    private const int ProtRead = 1, MapShared = 0x01, EINTR = 4;

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int memfd_create(string name, uint flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint pwrite(int fd, byte* buffer, nuint count, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint address, nuint length, int protection, int flags, int fd, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int munmap(nint address, nuint length);
}
