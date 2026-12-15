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

    private readonly byte[] _data;
    private readonly int _dataOffset;
    private readonly long[] _indices;

    private KwsparseImage(long size, int blockSize, long[] indices, byte[] data, int dataOffset)
    {
        Size = size;
        BlockSize = blockSize;
        _indices = indices;
        _data = data;
        _dataOffset = dataOffset;
    }

    /// <summary>The disk size in bytes.</summary>
    public long Size { get; }

    public int BlockSize { get; }

    /// <summary>Indices of the blocks that are stored (not all zeros), ascending.</summary>
    public IReadOnlyList<long> Indices => _indices;

    /// <summary>The content of the i-th stored block (disk block <c>Indices[i]</c>).</summary>
    public ReadOnlySpan<byte> GetBlock(int i) => _data.AsSpan(_dataOffset + i * BlockSize, BlockSize);

    /// <summary>Decodes an image, gzip-compressed or not.</summary>
    public static KwsparseImage Parse(ReadOnlySpan<byte> bytes)
    {
        byte[] raw = bytes is [0x1F, 0x8B, ..] ? Gunzip(bytes) : bytes.ToArray();
        if (raw.Length < HeaderSize || !raw.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("not a kwsparse image (bad magic)");
        long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(8));
        int blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(16));
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(20));
        if (size < 0 || blockSize < 512 || (blockSize & (blockSize - 1)) != 0)
            throw new InvalidDataException($"kwsparse: bad geometry (size {size}, block size {blockSize})");
        long dataAt = HeaderSize + 8L * count;
        if (raw.Length != dataAt + (long)count * blockSize)
            throw new InvalidDataException($"kwsparse: {raw.Length} bytes, expected {dataAt + (long)count * blockSize} for {count} blocks");
        var indices = new long[count];
        long prev = -1;
        for (int i = 0; i < count; i++)
        {
            long b = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(HeaderSize + 8 * i));
            if (b <= prev || (b + 1) * blockSize > size) throw new InvalidDataException($"kwsparse: bad or unsorted block index {b}");
            indices[i] = prev = b;
        }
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
        stream.Write(_data, _dataOffset, _indices.Length * BlockSize);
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
    public void WriteImageFile(string path)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        if (OperatingSystem.IsWindows()) MakeSparse(file.SafeFileHandle);
        file.SetLength(Size);
        // (blocks that follow one another on the disk follow one another here too: a write for each run of them)
        for (int i = 0; i < _indices.Length;)
        {
            int run = 1;
            while (i + run < _indices.Length && _indices[i + run] == _indices[i] + run) run++;
            RandomAccess.Write(file.SafeFileHandle, _data.AsSpan(_dataOffset + i * BlockSize, run * BlockSize), _indices[i] * BlockSize);
            i += run;
        }
        file.Flush(flushToDisk: true);
    }

    // NTFS fills the gap with zeros on disk when a file is written far past its end unless the file is sparse
    private static void MakeSparse(SafeFileHandle handle)
    {
        const uint FSCTL_SET_SPARSE = 0x000900C4;
        DeviceIoControl(handle, FSCTL_SET_SPARSE, 0, 0, 0, 0, out _, 0);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint inBuffer, int inSize, nint outBuffer, int outSize, out int returned, nint overlapped);
}
