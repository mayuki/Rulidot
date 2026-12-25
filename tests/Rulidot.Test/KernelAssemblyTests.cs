using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Rulidot.Host;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Test;

/// <summary>The kernel's saved assemblies (<see cref="KernelAssembly"/>): the repository's kernel/, and which others run.</summary>
public class KernelAssemblyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m";

    private const string DirectoryPrefix = "rulidot-test-assembly-";

    /// <summary>
    /// A directory for a copy of the kernel's assemblies. Windows does not delete the file of an assembly
    /// that a process has loaded, and a kernel's load context lasts as long as the process: there a run leaves its
    /// assemblies behind, and a later run removes them.
    /// </summary>
    private static string CreateDirectory()
    {
        // Left an hour ago: not by a run that is still going on
        foreach (string left in Directory.GetDirectories(Path.GetTempPath(), DirectoryPrefix + "*"))
            if (Directory.GetCreationTimeUtc(left) < DateTime.UtcNow.AddHours(-1)) DeleteDirectory(left);
        return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), DirectoryPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    /// <summary>Removes the directory, or on Windows what of it the system lets go.</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string RepositoryKernelOrSkip()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "kernel", "unkernel.cil.dll");
            if (File.Exists(candidate)) return candidate;
        }
        Assert.Skip("the repository's kernel/unkernel.cil.dll was not found");
        return null;
    }

    [Fact]
    public void AKernelIsNamedByItsAssemblyWithOrWithoutTheExtension()
    {
        string directory = Path.Combine("some", "kernel");
        foreach (string kernel in new[] { "unkernel", "unkernel.cil.dll" })
        {
            Assert.Equal(Path.Combine(directory, "unkernel.cil.dll"), KernelAssembly.GetPath(Path.Combine(directory, kernel)));
            Assert.Equal(Path.Combine(directory, "unkernel.smp.cil.dll"), KernelAssembly.GetSmpPath(Path.Combine(directory, kernel)));
        }
        // (WebAssembly was once what a kernel was: it is told so)
        Assert.Contains("WebAssembly", Assert.Throws<NotSupportedException>(() => KernelAssembly.GetPath("unkernel.wasm")).Message);
        Assert.False(LinuxMachine.IsKernelThere("unkernel.wasm"));
        Assert.Throws<NotSupportedException>(() => LinuxMachine.Create(new LinuxMachineOptions { KernelPath = "unkernel.wasm" }));
    }

    /// <summary>
    /// The repository's kernel assemblies go stale with any change to Rulidot.Runtime, kernel/cpu or kernel/modules: then
    /// there is no kernel to run until eng/update-kernel makes them again. Reported as a skip, not a failure.
    /// </summary>
    [Theory]
    [InlineData(false), InlineData(true)]
    public void TheRepositorysKernelAssembliesAreCurrent(bool smp)
    {
        string kernel = RepositoryKernelOrSkip();
        string assembly = smp ? KernelAssembly.GetSmpPath(kernel) : kernel;
        var status = KernelAssembly.Check(assembly);
        Assert.SkipWhen(status == KernelAssemblyStatus.Stale,
            $"{Path.GetFileName(assembly)} is stale (Rulidot.Runtime, kernel/cpu or kernel/modules changed): run eng/update-kernel to make it again");
        Assert.Equal(KernelAssemblyStatus.Current, status);
        // The kernel's CPU for guest code and its drivers are one with the kernel
        Assert.Equal(KernelSources.Cpu, KernelAssembly.CpuSources(assembly));
        Assert.Equal(KernelSources.Modules, KernelAssembly.ModuleSources(assembly));
    }

    /// <summary>
    /// The repository's saved kernel assemblies keep the kernels' modules (eng/update-kernel), which is all that a
    /// start takes of a kernel beside its code: the initramfs, the command line, the data disk's template and the
    /// data, and what linked it, by which its snapshots are matched.
    /// </summary>
    [Fact]
    public void TheRepositorysKernelAssemblyKeepsTheKernelsModule()
    {
        string kernelPath = RepositoryKernelOrSkip();
        var up = TestKernels.Module(kernelPath);
        foreach (var kept in new[] { up, TestKernels.SmpModuleOrSkip(kernelPath) })
        {
            // (the kernel is linked at 64 KiB, which makes its accesses of a structure's fields cheaper)
            Assert.All(kept.Data.Where(segment => segment.Mode == SegmentMode.Active), segment => Assert.True((ulong)segment.Offset.Value >= 65536));
            Assert.Equal("console=hvc0 rdinit=/init", KernelHost.GetBundledBoot(kept).CommandLine);
            Assert.True(KernelHost.GetBundledBoot(kept).Initrd is { Length: > 0 });
            Assert.Equal(KernelHost.GetBundledBoot(up).Initrd, KernelHost.GetBundledBoot(kept).Initrd);
            Assert.True(KernelHost.GetBundledDataDiskTemplate(kept) is { Length: > 0 });
            Assert.Contains(kept.Data, segment => segment.Data.Span.IndexOf("Linux version "u8) >= 0);
            Assert.StartsWith("Rilica ", System.Text.Encoding.UTF8.GetString(kept.GetCustomSection(KernelHost.LinkSection)!.Data.Span));
        }
    }

    /// <summary>
    /// A kernel's assembly is all that a machine takes, wherever it is: one of one CPU, and the SMP kernel's beside it of
    /// several. On copies of the repository's assemblies.
    /// </summary>
    [Fact]
    public async Task AMachineRunsWithTheAssembliesAlone()
    {
        string repository = RepositoryKernelOrSkip();
        Assert.SkipWhen(KernelAssembly.Check(repository) != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel to make it again");
        string dir = CreateDirectory();
        try
        {
            string kernel = Path.Combine(dir, "other");
            var options = new LinuxMachineOptions { KernelPath = kernel, MemoryMiB = 128 };
            Assert.False(LinuxMachine.IsKernelThere(kernel));
            Assert.Throws<FileNotFoundException>(() => LinuxMachine.Create(options));
            File.Copy(repository, Path.Combine(dir, "other.cil.dll"));
            Assert.True(LinuxMachine.IsKernelThere(kernel));

            Assert.Equal("1\n9004500500\naarch64\n", await RunAsync(options));
            // (without an SMP kernel there is one CPU, whatever is asked for)
            Assert.Equal("1\n9004500500\naarch64\n", await RunAsync(options with { Cpus = 2 }));
            File.Copy(KernelAssembly.GetSmpPath(repository), Path.Combine(dir, "other.smp.cil.dll"));
            Assert.Equal("2\n9004500500\naarch64\n", await RunAsync(options with { Cpus = 2 }));
        }
        finally
        {
            DeleteDirectory(dir);
        }

        static async Task<string> RunAsync(LinuxMachineOptions options)
        {
            await using var machine = LinuxMachine.Create(options);
            await machine.StartAsync(Token);
            var r = await machine.ExecuteAsync("sh", ["-c", "nproc; " + Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
            Assert.Equal(0, r.ExitCode);
            return r.StandardOutput;
        }
    }

    /// <summary>
    /// An assembly that is not of this build's sources is refused when the machine is made, with what is to be done: one
    /// compiled for another Rulidot.Runtime, and one with the kernel's CPU of other sources. On copies of the repository's
    /// assembly that say so.
    /// </summary>
    [Fact]
    public void AnAssemblyOfOtherSourcesIsRefused()
    {
        string repository = RepositoryKernelOrSkip();
        Assert.SkipWhen(KernelAssembly.Check(repository) != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel to make it again");
        string dir = CreateDirectory();
        try
        {
            byte[] assembly = File.ReadAllBytes(repository);
            foreach (string source in new[] { SavedAssembly.RuntimeSourceHash, KernelSources.Cpu, KernelSources.Modules })
            {
                string stale = Path.Combine(dir, source[..8] + ".cil.dll");
                File.WriteAllBytes(stale, WithConstant(assembly, source, new string('0', source.Length)));
                Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(stale));
                var refused = Assert.Throws<InvalidDataException>(() => LinuxMachine.Create(new LinuxMachineOptions { KernelPath = stale, MemoryMiB = 128 }));
                Assert.Contains(stale, refused.Message);
                Assert.Contains("eng/update-kernel", refused.Message);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    /// <summary>The assembly with another value of its constants (literal fields) that have a value.</summary>
    private static byte[] WithConstant(byte[] assembly, string value, string other)
    {
        byte[] changed = [.. assembly];
        using var pe = new PEReader(new MemoryStream(assembly));
        var md = pe.GetMetadataReader();
        int blobs = pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.Blob);
        int found = 0;
        for (int row = 1; row <= md.GetTableRowCount(TableIndex.Constant); row++)
        {
            var constant = md.GetConstant(MetadataTokens.ConstantHandle(row));
            var blob = md.GetBlobReader(constant.Value);
            if (constant.TypeCode != ConstantTypeCode.String || blob.Length != 2 * value.Length || blob.ReadUTF16(blob.Length) != value) continue;
            // (the blob's length, which is of two bytes for these, is before it)
            int at = blobs + MetadataTokens.GetHeapOffset(constant.Value) + 2;
            Encoding.Unicode.GetBytes(other).CopyTo(changed, at);
            found++;
        }
        Assert.NotEqual(0, found);
        return changed;
    }

    [Fact]
    public void AFileThatIsNoKernelsAssemblyIsInvalid()
    {
        string bogus = Path.Combine(Path.GetTempPath(), $"rulidot-test-{Guid.NewGuid():N}.cil.dll");
        Assert.Equal(KernelAssemblyStatus.Missing, KernelAssembly.Check(bogus));
        try
        {
            File.WriteAllText(bogus, "not an assembly");
            Assert.Equal(KernelAssemblyStatus.Invalid, KernelAssembly.Check(bogus));
            Assert.Throws<InvalidDataException>(() => LinuxMachine.Create(new LinuxMachineOptions { KernelPath = bogus }));
            Assert.Equal(KernelAssemblyStatus.Invalid, KernelAssembly.Check(typeof(KernelAssemblyTests).Assembly.Location));
        }
        finally
        {
            File.Delete(bogus);
        }
    }

    /// <summary>
    /// What a saved assembly's metadata says is noted beside the precompiled images for the next process
    /// (<see cref="KernelAssembly.Prime"/>): a note is written where the file had to be read, taken in place of
    /// reading the file where it is of the file as it is, and passed over where it is of another file or time.
    /// </summary>
    [Fact]
    public void WhatASavedAssemblySaysIsNotedForTheNextProcess()
    {
        string saved = RepositoryKernelOrSkip();
        var expected = KernelAssembly.Check(saved);
        string id = KernelAssembly.IdOf(saved)!;
        var directory = Directory.CreateTempSubdirectory("rulidot-notes-");
        try
        {
            // (copies: a file this process has not asked about yet)
            string Copy(string name)
            {
                string copy = Path.Combine(directory.FullName, name);
                File.Copy(saved, copy);
                return copy;
            }
            string notes = Path.Combine(directory.FullName, "kernels");

            // Read, and noted
            string first = Copy("first.cil.dll");
            KernelAssembly.Prime(first, notes);
            string note = Assert.Single(Directory.GetFiles(notes, "saved-*.txt"));
            string[] lines = File.ReadAllLines(note);
            Assert.Equal(6, lines.Length);
            Assert.StartsWith(first + "|", lines[1]);
            Assert.Equal(expected, KernelAssembly.Check(first));
            Assert.Equal([id, SavedAssembly.RuntimeSourceHash, KernelSources.Cpu, KernelSources.Modules], lines[2..]);

            // A note of the file as it is stands for the file: here one that says another kernel's ID
            string second = Copy("second.cil.dll");
            var file = new FileInfo(second);
            string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            string noteOfSecond = Path.Combine(notes, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
            File.WriteAllLines(noteOfSecond, [lines[0], key, new string('0', 64), .. lines[3..]]);
            KernelAssembly.Prime(second, notes);
            Assert.Equal(new string('0', 64), KernelAssembly.IdOf(second));

            // A note that is of the file at another time is passed over, and written anew
            string third = Copy("third.cil.dll");
            file = new FileInfo(third);
            key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            string noteOfThird = Path.Combine(notes, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
            File.WriteAllLines(noteOfThird, [lines[0], $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks - 1}", new string('0', 64), .. lines[3..]]);
            KernelAssembly.Prime(third, notes);
            Assert.Equal(id, KernelAssembly.IdOf(third));
            Assert.Equal(expected, KernelAssembly.Check(third));
            Assert.Equal(key, File.ReadAllLines(noteOfThird)[1]);

            // No file, no note; and a directory that cannot be made is no error
            KernelAssembly.Prime(Path.Combine(directory.FullName, "none.cil.dll"), notes);
            Assert.Equal(3, Directory.GetFiles(notes, "saved-*.txt").Length);
            string blocked = Path.Combine(directory.FullName, "blocked");
            File.WriteAllText(blocked, "a file where the directory would be");
            KernelAssembly.Prime(Copy("fourth.cil.dll"), Path.Combine(blocked, "kernels"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
