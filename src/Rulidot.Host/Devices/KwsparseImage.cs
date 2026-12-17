using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Devices;

/// <summary>
/// A "kwsparse" image: upstream's sparse disk format, used for the data disk template (the bundle's
/// <c>unkernel.datadisk</c> custom section). Usually gzip-compressed. Layout (little-endian):
/// <code>
///   0      "KWSPARS1"       magic
///   8      u64 size         disk size in bytes
///   16     u32 blockSize    4096
///   20     u32 count N
///   24     N x u64          block indices, strictly ascending
///   24+8N  N x blockSize    block data (every other block reads as zeros)
/// </code>
/// </summary>
public sealed class KwsparseImage
{
    private const int HeaderSize = 24;
    private static ReadOnlySpan<byte> Magic => "KWSPARS1"u8;

    // The blocks' data: in memory, or in the image's own file from _dataOffset on (OpenFile)
    private readonly byte[]? _data;
    private readonly SafeFileHandle? _file;
    private readonly long _dataOffset;
    private readonly long[] _indices;

    private KwsparseImage(long size, int blockSize, long[] indices, byte[] data, int dataOffset)
    {
        Size = size;
        BlockSize = blockSize;
        _indices = indices;
        _data = data;
        _dataOffset = dataOffset;
    }

    private KwsparseImage(long size, int blockSize, long[] indices, SafeFileHandle file, long dataOffset)
    {
        Size = size;
        BlockSize = blockSize;
        _indices = indices;
        _file = file;
        _dataOffset = dataOffset;
    }

    /// <summary>The blocks' data is in the image's file, not in this process's memory (<see cref="OpenFile"/>).</summary>
    public bool IsInFile => _file is not null;

    /// <summary>The disk size in bytes.</summary>
    public long Size { get; }

    public int BlockSize { get; }

    /// <summary>Indices of the blocks that are stored (not all zeros), ascending.</summary>
    public IReadOnlyList<long> Indices => _indices;

    /// <summary>The content of the i-th stored block (disk block <c>Indices[i]</c>).</summary>
    public ReadOnlySpan<byte> GetBlock(int i)
    {
        if (_data is not null) return _data.AsSpan((int)_dataOffset + i * BlockSize, BlockSize);
        byte[] block = new byte[BlockSize];
        ReadFile(_file!, _dataOffset + (long)i * BlockSize, block);
        return block;
    }

    private static void ReadFile(SafeFileHandle file, long offset, Span<byte> into)
    {
        while (!into.IsEmpty)
        {
            int n = RandomAccess.Read(file, into, offset);
            if (n == 0) throw new EndOfStreamException("the kwsparse image's file is shorter than it was");
            offset += n;
            into = into[n..];
        }
    }

    /// <summary>
    /// Opens an image file that is not compressed, as <see cref="WriteTo"/> writes one: its header and the blocks'
    /// indices are read, and the blocks' data stays in the file, which the image keeps open.
    /// <see cref="WriteImageFile"/> then copies the data from file to file, with nothing of it in this process's
    /// memory where the system copies between files itself (Linux). A compressed file is read and decoded whole
    /// (<see cref="Parse"/>). The file is to stay as it is while the image is used.
    /// </summary>
    public static KwsparseImage OpenFile(string path)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            long length = RandomAccess.GetLength(file);
            Span<byte> header = stackalloc byte[HeaderSize];
            if (length >= 2)
            {
                ReadFile(file, 0, header[..2]);
                if (header is [0x1F, 0x8B, ..])
                {
                    byte[] whole = new byte[length];
                    ReadFile(file, 0, whole);
                    file.Dispose();
                    return Parse(whole);
                }
            }
            if (length < HeaderSize) throw new InvalidDataException("not a kwsparse image (bad magic)");
            ReadFile(file, 0, header);
            var (size, blockSize, count) = ReadHeader(header);
            long dataAt = HeaderSize + 8L * count;
            if (length != dataAt + (long)count * blockSize)
                throw new InvalidDataException($"kwsparse: {length} bytes, expected {dataAt + (long)count * blockSize} for {count} blocks");
            byte[] words = new byte[8 * count];
            ReadFile(file, HeaderSize, words);
            return new KwsparseImage(size, blockSize, ReadIndices(words, count, size, blockSize), file, dataAt);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static (long Size, int BlockSize, int Count) ReadHeader(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < HeaderSize || !raw[..8].SequenceEqual(Magic))
            throw new InvalidDataException("not a kwsparse image (bad magic)");
        long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw[8..]);
        int blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[16..]);
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw[20..]);
        if (size < 0 || count < 0 || blockSize < 512 || (blockSize & (blockSize - 1)) != 0)
            throw new InvalidDataException($"kwsparse: bad geometry (size {size}, block size {blockSize})");
        return (size, blockSize, count);
    }

    private static long[] ReadIndices(ReadOnlySpan<byte> words, int count, long size, int blockSize)
    {
        var indices = new long[count];
        long prev = -1;
        for (int i = 0; i < count; i++)
        {
            long b = (long)BinaryPrimitives.ReadUInt64LittleEndian(words[(8 * i)..]);
            if (b <= prev || (b + 1) * blockSize > size) throw new InvalidDataException($"kwsparse: bad or unsorted block index {b}");
            indices[i] = prev = b;
        }
        return indices;
    }

    /// <summary>Decodes an image, gzip-compressed or not.</summary>
    public static KwsparseImage Parse(ReadOnlySpan<byte> bytes)
    {
        byte[] raw = bytes is [0x1F, 0x8B, ..] ? Gunzip(bytes) : bytes.ToArray();
        var (size, blockSize, count) = ReadHeader(raw);
        long dataAt = HeaderSize + 8L * count;
        if (raw.Length != dataAt + (long)count * blockSize)
            throw new InvalidDataException($"kwsparse: {raw.Length} bytes, expected {dataAt + (long)count * blockSize} for {count} blocks");
        var indices = ReadIndices(raw.AsSpan(HeaderSize, 8 * count), count, size, blockSize);
        return new KwsparseImage(size, blockSize, indices, raw, (int)dataAt);
    }

    private static byte[] Gunzip(ReadOnlySpan<byte> bytes)
    {
        using var input = new MemoryStream(bytes.ToArray());
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// An image of <paramref name="size"/> bytes with the given 4096-byte blocks (by index, in any order; a block
    /// that is all zeros is left out).
    /// </summary>
    public static KwsparseImage Create(long size, IEnumerable<KeyValuePair<long, byte[]>> blocks)
    {
        const int blockSize = MemoryBlockDevice.OverlayBlockSize;
        var kept = blocks.Where(b => b.Value.AsSpan().IndexOfAnyExcept((byte)0) >= 0).OrderBy(b => b.Key).ToArray();
        var data = new byte[(long)kept.Length * blockSize];
        var indices = new long[kept.Length];
        for (int i = 0; i < kept.Length; i++)
        {
            var (index, block) = kept[i];
            if (block.Length != blockSize || index < 0 || (index + 1) * blockSize > size || (i > 0 && index == indices[i - 1]))
                throw new ArgumentException($"kwsparse: bad block {index} ({block.Length} bytes) for a disk of {size} bytes", nameof(blocks));
            indices[i] = index;
            block.CopyTo(data, (long)i * blockSize);
        }
        return new KwsparseImage(size, blockSize, indices, data, 0);
    }

    /// <summary>Writes the image as <see cref="Parse"/> reads it, not compressed.</summary>
    public void WriteTo(Stream stream)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)Size);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)BlockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)_indices.Length);
        stream.Write(header);
        Span<byte> word = stackalloc byte[8];
        foreach (long index in _indices)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(word, (ulong)index);
            stream.Write(word);
        }
        if (_data is not null)
        {
            stream.Write(_data, (int)_dataOffset, _indices.Length * BlockSize);
            return;
        }
        byte[] buffer = new byte[1 << 20];
        for (long at = 0, end = (long)_indices.Length * BlockSize; at < end;)
        {
            int n = (int)Math.Min(buffer.Length, end - at);
            ReadFile(_file!, _dataOffset + at, buffer.AsSpan(0, n));
            stream.Write(buffer, 0, n);
            at += n;
        }
    }

    /// <summary>An in-memory disk with this content (writes stay in memory).</summary>
    public MemoryBlockDevice ToMemoryDevice()
    {
        if (BlockSize != MemoryBlockDevice.OverlayBlockSize)
            throw new NotSupportedException($"kwsparse block size {BlockSize}, need {MemoryBlockDevice.OverlayBlockSize}");
        var disk = new MemoryBlockDevice(Size);
        for (int i = 0; i < _indices.Length; i++) disk.LoadBlock(_indices[i], GetBlock(i));
        return disk;
    }

    /// <summary>
    /// Writes the image to a new disk image file: a sparse file of <see cref="Size"/> bytes with the stored blocks.
    /// Fails if the file exists.
    /// </summary>
    public void WriteImageFile(string path) => WriteImageFile(path, s_copyInSystem);

    // (copyInSystem false: an image file's blocks are read and written, as where the system does not copy between files)
    internal void WriteImageFile(string path, bool copyInSystem)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        if (OperatingSystem.IsWindows()) MakeSparse(file.SafeFileHandle);
        file.SetLength(Size);
        byte[]? buffer = null;
        // (blocks that follow one another on the disk follow one another here too: a write for each run of them)
        for (int i = 0; i < _indices.Length;)
        {
            int run = 1;
            while (i + run < _indices.Length && _indices[i + run] == _indices[i] + run) run++;
            if (_data is not null) RandomAccess.Write(file.SafeFileHandle, _data.AsSpan((int)_dataOffset + i * BlockSize, run * BlockSize), _indices[i] * BlockSize);
            else CopyFromFile(_dataOffset + (long)i * BlockSize, file.SafeFileHandle, _indices[i] * BlockSize, (long)run * BlockSize, copyInSystem, ref buffer);
            i += run;
        }
        file.Flush(flushToDisk: true);
    }

    // A run of blocks from the image's file to a disk image's: by the system itself where it copies between files
    // (Linux's copy_file_range: nothing of the data comes into this process), else read and written
    private void CopyFromFile(long from, SafeFileHandle to, long toOffset, long length, bool copyInSystem, ref byte[]? buffer)
    {
        if (OperatingSystem.IsLinux() && copyInSystem)
        {
            bool heldIn = false, heldOut = false;
            try
            {
                _file!.DangerousAddRef(ref heldIn);
                to.DangerousAddRef(ref heldOut);
                while (length > 0)
                {
                    long n = copy_file_range((int)_file.DangerousGetHandle(), ref from, (int)to.DangerousGetHandle(), ref toOffset, (nuint)length, 0);
                    if (n <= 0) break; // (another file system, a system without the call: what is left is read and written)
                    length -= n;
                }
            }
            finally
            {
                if (heldIn) _file!.DangerousRelease();
                if (heldOut) to.DangerousRelease();
            }
        }
        buffer ??= new byte[1 << 20];
        while (length > 0)
        {
            int n = (int)Math.Min(buffer.Length, length);
            ReadFile(_file!, from, buffer.AsSpan(0, n));
            RandomAccess.Write(to, buffer.AsSpan(0, n), toOffset);
            from += n; toOffset += n; length -= n;
        }
    }

    // RULIDOT_KWSPARSE_COPY=0: an image file's blocks are read and written, not copied by the system
    private static readonly bool s_copyInSystem = Environment.GetEnvironmentVariable("RULIDOT_KWSPARSE_COPY") != "0";

    [DllImport("libc", SetLastError = true)]
    private static extern long copy_file_range(int fdIn, ref long offIn, int fdOut, ref long offOut, nuint length, uint flags);

    // NTFS fills the gap with zeros on disk when a file is written far past its end unless the file is sparse
    private static void MakeSparse(SafeFileHandle handle)
    {
        const uint FSCTL_SET_SPARSE = 0x000900C4;
        DeviceIoControl(handle, FSCTL_SET_SPARSE, 0, 0, 0, 0, out _, 0);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint inBuffer, int inSize, nint outBuffer, int outSize, out int returned, nint overlapped);
}
