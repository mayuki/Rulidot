using Rulidot.Containers.Sandboxes;

namespace Rulidot.Containers.Test;

/// <summary>
/// What the containers take of the kernel (<see cref="SandboxKernel"/>): a kernel's assembly is told by its path,
/// length and time, and the kernel's release is found in its data. The linked kernel itself is a Native AOT
/// executable's, which these tests are not: it is run by hand (docs/architecture.md, Start-up).
/// </summary>
public class SandboxKernelTests
{
    [Fact]
    public void AKernelIsToldByItsAssemblysPathLengthAndTime()
    {
        string directory = Path.Combine(Path.GetTempPath(), "rulidot-sandbox-kernel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string kernel = Path.Combine(directory, "unkernel.cil.dll");
            // (without the file, where it would be)
            Assert.Equal(kernel, SandboxKernel.Identity(kernel));
            File.WriteAllBytes(kernel, new byte[1234]);
            var time = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(kernel, time);
            Assert.Equal($"{kernel}|1234|{time.Ticks}", SandboxKernel.Identity(kernel));
            Assert.Equal(SandboxKernel.Identity(kernel), SandboxKernel.Identity(Path.Combine(directory, "unkernel")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheReleaseIsInTheKernelsData()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        string? release = SandboxKernel.Release(kernel);
        Assert.NotNull(release);
        Assert.Matches(@"^\d+\.\d+\.\d+", release);
        // (where an application with the kernel linked in looks, too: the segments of the module's data)
        var module = SandboxKernel.Module(kernel);
        Assert.Equal(release, module.Data.Select(segment => SandboxKernel.ReleaseIn(segment.Data.Span)).FirstOrDefault(found => found is not null));
        Assert.Null(SandboxKernel.Release(null));
        Assert.Null(SandboxKernel.ReleaseIn("Linux version %s"u8));
    }
}
