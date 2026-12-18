using Rulidot.Containers.Sandboxes;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Containers.Test;

/// <summary>
/// What the containers take of the kernel (<see cref="SandboxKernel"/>): a kernel file is told by its path, length
/// and time as the keys of templates and grown disks always had it, a kernel without a file by its saved assembly
/// beside where the file would be, and the kernel's release is found in its data as it is in its file (what an
/// application with the kernel linked in and no file reads it from). The linked kernel itself is a Native AOT
/// executable's, which these tests are not: it is run by hand (docs/architecture.md, Start-up).
/// </summary>
public class SandboxKernelTests
{
    [Fact]
    public void AKernelFileIsToldByItsPathLengthAndTime()
    {
        string directory = Path.Combine(Path.GetTempPath(), "rulidot-sandbox-kernel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string kernel = Path.Combine(directory, "unkernel.wasm");
            File.WriteAllBytes(kernel, new byte[1234]);
            var time = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(kernel, time);
            // (as the keys had it before: the templates and grown disks of a store are still its)
            Assert.Equal($"{kernel}|1234|{time.Ticks}", SandboxKernel.Identity(kernel));

            // Without the file, its saved assembly beside where it would be; without that, where the file would be
            File.Delete(kernel);
            Assert.Equal(kernel, SandboxKernel.Identity(kernel));
            string saved = Path.Combine(directory, "unkernel.cil.dll");
            File.WriteAllBytes(saved, new byte[99]);
            File.SetLastWriteTimeUtc(saved, time);
            Assert.Equal($"{saved}|99|{time.Ticks}", SandboxKernel.Identity(kernel));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheReleaseIsInTheKernelsDataAsInItsFile()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null || !File.Exists(kernel), "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        string? fromFile = SandboxKernel.Release(kernel);
        Assert.NotNull(fromFile);
        Assert.Matches(@"^\d+\.\d+\.\d+", fromFile);
        // (where an application with the kernel linked in and no file looks: the segments of the module's data)
        var module = WasmModule.OpenFile(kernel);
        Assert.Equal(fromFile, module.Data.Select(segment => SandboxKernel.ReleaseIn(segment.Data.Span)).FirstOrDefault(release => release is not null));
        Assert.Null(SandboxKernel.Release(null));
        Assert.Null(SandboxKernel.ReleaseIn("Linux version %s"u8));
    }
}
