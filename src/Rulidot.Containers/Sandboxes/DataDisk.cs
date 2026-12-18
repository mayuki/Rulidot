using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// Disks made from the kernel's data disk template (an ext4 image labelled <c>kwdata</c>, which the base
/// <c>init</c> mounts on <c>/data</c>): a container's disk, and volumes, whose label is changed so that only the
/// container's disk is taken for <c>/data</c>.
/// </summary>
internal static class DataDisk
{
    private const int Superblock = 1024;
    private const int LabelOffset = Superblock + 0x78, LabelLength = 16;
    private const int RoCompatOffset = Superblock + 0x64, ChecksumOffset = Superblock + 0x3FC;
    private const uint MetadataChecksum = 0x400;
    private const ushort Magic = 0xEF53;

    private static readonly Lock TemplateLock = new();
    private static readonly Dictionary<string, byte[]> Templates = [];

    /// <summary>
    /// Writes a disk image made from the template, <paramref name="size"/> bytes (sparse; the guest grows the file
    /// system to it), or from <paramref name="grown"/>, the template as a guest has grown it to that size before
    /// (<see cref="GrowAsync"/>): a disk whose file system fills it already, which a guest mounts without the
    /// tenth of a second that growing it takes.
    /// </summary>
    public static void Create(string kernelPath, string path, long size, string? label = null, KwsparseImage? grown = null)
    {
        var image = grown is not null && grown.Size == size ? grown : Template(kernelPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        image.WriteImageFile(temp);
        using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
        {
            if (label is not null) Relabel(file, label);
            if (file.Length < size) file.SetLength(size);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static KwsparseImage Template(string kernelPath)
    {
        byte[] template;
        lock (TemplateLock)
        {
            if (!Templates.TryGetValue(kernelPath, out template!))
            {
                // (the template is one small section of the kernel file: the rest is not read. Without a file, the
                // linked kernel's module has it)
                var module = SandboxKernel.Module(kernelPath);
                template = KernelHost.GetBundledDataDiskTemplate(module)
                    ?? throw new InvalidOperationException($"{kernelPath} has no data disk template to make a disk from");
                Templates[kernelPath] = template;
            }
        }
        return KwsparseImage.Parse(template);
    }

    /// <summary>
    /// The template as a guest makes it for a disk of <paramref name="size"/> bytes: a machine boots on a disk in
    /// memory that holds the template, its init mounts the disk and grows the file system to it, as it does for a
    /// container's new disk, and the disk is unmounted. What the disk holds then is the image of a new disk that
    /// needs no growing. (Its file system is the template's, grown by the kernel that will mount it.)
    /// </summary>
    public static async Task<KwsparseImage> GrowAsync(string kernelPath, long size, SandboxOptions options)
    {
        var template = Template(kernelPath);
        using var disk = new MemoryBlockDevice(size);
        for (int i = 0; i < template.Indices.Count; i++) disk.LoadBlock(template.Indices[i], template.GetBlock(i));
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = kernelPath,
            MemoryMiB = 256,
            ExtraCommandLine = "kw.root=base",
            Disks = [disk],
            Precompile = options.Precompile,
            PrecompilerOptions = new KernelPrecompilerOptions { Progress = options.PrecompileProgress },
            ConsoleCaptureLimit = 64 * 1024,
            Log = options.Log,
        });
        await machine.StartAsync();
        // (the init has mounted and grown it by the time the first program runs)
        var result = await machine.ExecuteAsync("/bin/busybox", ["sh", "-c", "mountpoint -q /data && sync && umount /data"],
            new GuestProcessOptions { User = "root", WorkingDirectory = "/", Timeout = TimeSpan.FromSeconds(60) });
        if (result.ExitCode != 0)
            throw new ContainerException($"the data disk template could not be grown to {size >> 20} MiB: {(result.StandardError.Trim() is { Length: > 0 } e ? e : "the base did not mount it")}");
        await machine.StopAsync();
        return disk.ToImage();
    }

    /// <summary>Sets an ext4 file system's volume label (and the superblock's checksum, when it has one).</summary>
    internal static void Relabel(FileStream file, string label)
    {
        byte[] block = new byte[Superblock + 1024];
        file.Position = 0;
        file.ReadExactly(block);
        if (BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(Superblock + 0x38)) != Magic)
            throw new InvalidDataException("the data disk template is not ext4");
        byte[] name = Encoding.ASCII.GetBytes(label);
        if (name.Length > LabelLength) throw new ArgumentException("an ext4 label has at most 16 characters", nameof(label));
        bool checksummed = (BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(RoCompatOffset)) & MetadataChecksum) != 0;
        if (checksummed && SuperblockChecksum(block) != BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(ChecksumOffset)))
            throw new InvalidDataException("the data disk template's superblock checksum does not match");
        block.AsSpan(LabelOffset, LabelLength).Clear();
        name.CopyTo(block, LabelOffset);
        if (checksummed) BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(ChecksumOffset), SuperblockChecksum(block));
        file.Position = Superblock;
        file.Write(block, Superblock, 1024);
    }

    /// <summary>The bytes a disk image takes on the host's disk (its length counts the holes, which take nothing).</summary>
    public static long AllocatedSize(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                uint low = GetCompressedFileSizeW(path, out uint high);
                if (low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0) throw new Win32Exception();
                return (long)high << 32 | low;
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return SumOfDataExtents(path);
        }
        catch (Exception e) when (e is IOException or Win32Exception or DllNotFoundException or EntryPointNotFoundException) { }
        return new FileInfo(path).Length;
    }

    // Walks the file's data extents with lseek(SEEK_DATA/SEEK_HOLE); a file system without them reports one extent
    private static long SumOfDataExtents(string path)
    {
        int seekData = OperatingSystem.IsMacOS() ? 4 : 3, seekHole = OperatingSystem.IsMacOS() ? 3 : 4;
        const int ENXIO = 6;
        using var handle = File.OpenHandle(path);
        int fd = (int)handle.DangerousGetHandle();
        long length = RandomAccess.GetLength(handle), total = 0;
        for (long offset = 0; offset < length;)
        {
            long data = lseek(fd, offset, seekData);
            if (data < 0)
            {
                if (Marshal.GetLastPInvokeError() == ENXIO) break; // only a hole is left
                throw new Win32Exception();
            }
            long hole = lseek(fd, data, seekHole);
            if (hole < 0) throw new Win32Exception();
            total += hole - data;
            offset = hole;
        }
        return total;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern long lseek(int fd, long offset, int whence);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

    // ext4: crc32c of the superblock up to its checksum field, seeded with ~0 and not inverted at the end
    private static uint SuperblockChecksum(byte[] block)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in block.AsSpan(Superblock, ChecksumOffset - Superblock))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0x82F63B78 & (0u - (crc & 1)));
        }
        return crc;
    }
}
