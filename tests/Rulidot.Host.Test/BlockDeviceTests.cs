using System.Buffers.Binary;
using System.IO.Compression;
using Rulidot.Devices;

namespace Rulidot.Host.Test;

public class BlockDeviceTests
{
    private static byte[] Pattern(int length, byte seed)
    {
        var b = new byte[length];
        for (int i = 0; i < length; i++) b[i] = (byte)(seed + i * 7);
        return b;
    }

    private static byte[] Read(IBlockDevice d, long offset, int length)
    {
        var b = new byte[length];
        d.ReadAsync(offset, b).AsTask().GetAwaiter().GetResult();
        return b;
    }

    [Fact]
    public async Task MemoryDeviceReadsZerosAndKeepsWrites()
    {
        using var d = new MemoryBlockDevice(1 << 20);
        Assert.Equal(new byte[8192], Read(d, 4096, 8192));
        var data = Pattern(6000, 1);
        await d.WriteAsync(1000, data, TestContext.Current.CancellationToken); // crosses block boundaries, unaligned
        Assert.Equal(data, Read(d, 1000, 6000));
        Assert.Equal(new byte[1000], Read(d, 0, 1000));
        Assert.Equal(2, d.BlockCount);
        await d.WriteZeroesAsync(0, 8192, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[8192], Read(d, 0, 8192));
        Assert.Throws<ArgumentOutOfRangeException>(() => Read(d, (1 << 20) - 512, 1024));
    }

    [Fact]
    public async Task CopyOnWriteOverlayLeavesTheBaseAlone()
    {
        using var baseDisk = new MemoryBlockDevice(64 * 1024);
        var original = Pattern(64 * 1024, 3);
        await baseDisk.WriteAsync(0, original, TestContext.Current.CancellationToken);

        using var overlay = new MemoryBlockDevice(baseDisk);
        Assert.Equal(original, Read(overlay, 0, original.Length));
        var patch = Pattern(100, 200);
        await overlay.WriteAsync(5000, patch, TestContext.Current.CancellationToken); // partial block: read-modify-write
        var expected = original.ToArray();
        patch.CopyTo(expected, 5000);
        Assert.Equal(expected, Read(overlay, 0, expected.Length));
        Assert.Equal(original, Read(baseDisk, 0, original.Length));

        await overlay.DiscardAsync(8192, 8192, TestContext.Current.CancellationToken); // whole blocks hide the base
        Assert.Equal(new byte[8192], Read(overlay, 8192, 8192));
        Assert.Equal(original.AsSpan(16384, 100).ToArray(), Read(overlay, 16384, 100));
    }

    [Fact]
    public async Task FileDeviceReadsPastTheEndAsZeros()
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Pattern(10_000, 9), TestContext.Current.CancellationToken);
            using (var d = new FileBlockDevice(path))
            {
                Assert.Equal(9728, d.Capacity); // whole sectors only
                Assert.False(d.IsReadOnly);
                await d.WriteAsync(512, Pattern(512, 77), TestContext.Current.CancellationToken);
                await d.FlushAsync(TestContext.Current.CancellationToken);
            }
            using (var d = new FileBlockDevice(path, readOnly: true))
            {
                Assert.Equal(Pattern(512, 77), Read(d, 512, 512));
                Assert.True(d.IsReadOnly);
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await d.WriteAsync(0, new byte[512], TestContext.Current.CancellationToken));
            }
            // A sparse image whose file is shorter than the disk would be still reads as zeros at the end
            File.WriteAllBytes(path, new byte[1024]);
            using var short1 = new FileBlockDevice(path);
            var buffer = Pattern(1024, 1);
            await short1.ReadAsync(0, buffer, TestContext.Current.CancellationToken);
            Assert.Equal(new byte[1024], buffer);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Encodes a kwsparse image (the format of the bundled data disk template).</summary>
    internal static byte[] Kwsparse(long size, params (long Index, byte[] Data)[] blocks)
    {
        var b = new byte[24 + 8 * blocks.Length + 4096 * blocks.Length];
        "KWSPARS1"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), (ulong)size);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), (uint)blocks.Length);
        for (int i = 0; i < blocks.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24 + 8 * i), (ulong)blocks[i].Index);
            blocks[i].Data.CopyTo(b, 24 + 8 * blocks.Length + 4096 * i);
        }
        return b;
    }

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Fastest)) gz.Write(data);
        return output.ToArray();
    }

    [Fact]
    public void KwsparseImagesDecodeToDisks()
    {
        var block1 = Pattern(4096, 5);
        var block9 = Pattern(4096, 50);
        var raw = Kwsparse(1 << 20, (1, block1), (9, block9));
        foreach (var bytes in new[] { raw, Gzip(raw) })
        {
            var image = KwsparseImage.Parse(bytes);
            Assert.Equal(1 << 20, image.Size);
            Assert.Equal([1L, 9L], image.Indices);
            using var disk = image.ToMemoryDevice();
            Assert.Equal(block1, Read(disk, 4096, 4096));
            Assert.Equal(block9, Read(disk, 9 * 4096, 4096));
            Assert.Equal(new byte[4096], Read(disk, 0, 4096));
        }
        Assert.Throws<InvalidDataException>(() => KwsparseImage.Parse("not an image at all, not even close"u8));
        Assert.Throws<InvalidDataException>(() => KwsparseImage.Parse(Kwsparse(4096, (2, block1)))); // block past the end
    }

    [Fact]
    public void KwsparseImagesBecomeSparseFiles()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(dir, "data.img");
            var block = Pattern(4096, 11);
            KwsparseImage.Parse(Kwsparse(64L << 20, (1000, block))).WriteImageFile(path);
            Assert.Equal(64L << 20, new FileInfo(path).Length);
            using var disk = new FileBlockDevice(path, readOnly: true);
            Assert.Equal(block, Read(disk, 1000 * 4096L, 4096));
            Assert.Equal(new byte[4096], Read(disk, 0, 4096));
            Assert.Throws<IOException>(() => KwsparseImage.Parse(Kwsparse(4096)).WriteImageFile(path)); // never overwrites
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// An image that is opened from its file leaves its blocks there: what it says of itself, the disk image file it
    /// writes (runs of blocks and single ones, copied by the system where it copies between files, and read and
    /// written where it does not), its blocks and its own bytes are those of the image decoded in memory. A
    /// compressed file is decoded whole, and a file that is not an image, or is cut short, is refused.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnImageOpenedFromItsFileIsCopiedFileToFile(bool bySystem)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            (long Index, byte[] Data)[] blocks = [(0, Pattern(4096, 1)), (1, Pattern(4096, 2)), (2, Pattern(4096, 3)), (700, Pattern(4096, 4)), (9000, Pattern(4096, 5)), (9001, Pattern(4096, 6))];
            byte[] raw = Kwsparse(64L << 20, blocks);
            string source = Path.Combine(dir, "grown.kwsparse");
            File.WriteAllBytes(source, raw);
            var inMemory = KwsparseImage.Parse(raw);
            var opened = KwsparseImage.OpenFile(source);
            Assert.True(opened.IsInFile);
            Assert.False(inMemory.IsInFile);
            Assert.Equal(inMemory.Size, opened.Size);
            Assert.Equal(inMemory.Indices, opened.Indices);
            for (int i = 0; i < blocks.Length; i++) Assert.Equal(blocks[i].Data, opened.GetBlock(i).ToArray());

            string fromFile = Path.Combine(dir, bySystem ? "a.img" : "b.img"), fromMemory = Path.Combine(dir, "m.img");
            opened.WriteImageFile(fromFile, copyInSystem: bySystem);
            inMemory.WriteImageFile(fromMemory);
            Assert.Equal(64L << 20, new FileInfo(fromFile).Length);
            Assert.Equal(File.ReadAllBytes(fromMemory), File.ReadAllBytes(fromFile));
            Assert.Throws<IOException>(() => opened.WriteImageFile(fromFile)); // never overwrites

            var again = new MemoryStream();
            opened.WriteTo(again);
            Assert.Equal(raw, again.ToArray());
            using (var disk = opened.ToMemoryDevice()) Assert.Equal(blocks[3].Data, Read(disk, 700 * 4096L, 4096));

            string compressed = Path.Combine(dir, "grown.gz");
            File.WriteAllBytes(compressed, Gzip(raw));
            var decoded = KwsparseImage.OpenFile(compressed);
            Assert.False(decoded.IsInFile);
            Assert.Equal(inMemory.Indices, decoded.Indices);

            string bad = Path.Combine(dir, "bad");
            File.WriteAllBytes(bad, raw.AsSpan(0, raw.Length - 100).ToArray());
            Assert.Throws<InvalidDataException>(() => KwsparseImage.OpenFile(bad));
            File.WriteAllBytes(bad, "not an image at all, not even close"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => KwsparseImage.OpenFile(bad));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AnInMemoryDisksContentBecomesAnImage()
    {
        // What a guest made of a disk that was loaded from an image: the image of more such disks
        var block1 = Pattern(4096, 5);
        using var disk = KwsparseImage.Parse(Kwsparse(1 << 20, (1, block1))).ToMemoryDevice();
        var written = Pattern(6000, 9);
        await disk.WriteAsync(40_000, written, TestContext.Current.CancellationToken);
        await disk.WriteAsync(8 * 4096, new byte[4096], TestContext.Current.CancellationToken); // zeros: not kept
        await disk.WriteZeroesAsync(100 * 4096, 4096, TestContext.Current.CancellationToken);

        var image = disk.ToImage();
        Assert.Equal(1 << 20, image.Size);
        Assert.Equal([1L, 9L, 10L, 11L], image.Indices);

        // As a file, and read again
        var stream = new MemoryStream();
        image.WriteTo(stream);
        var again = KwsparseImage.Parse(stream.ToArray());
        Assert.Equal(image.Indices, again.Indices);
        using var copy = again.ToMemoryDevice();
        Assert.Equal(block1, Read(copy, 4096, 4096));
        Assert.Equal(written, Read(copy, 40_000, 6000));
        Assert.Equal(new byte[4096], Read(copy, 8 * 4096, 4096));

        // Runs of blocks are written to a disk image file as they lie
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(dir, "data.img");
            again.WriteImageFile(path);
            using var file = new FileBlockDevice(path, readOnly: true);
            Assert.Equal(Read(copy, 0, 1 << 20), Read(file, 0, 1 << 20));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // An overlay holds only what was written to it
        using var overlay = new MemoryBlockDevice(disk);
        Assert.Throws<InvalidOperationException>(() => overlay.ToImage());
        Assert.Throws<ArgumentException>(() => KwsparseImage.Create(4096, [new(1, block1)])); // past the end
    }
}
