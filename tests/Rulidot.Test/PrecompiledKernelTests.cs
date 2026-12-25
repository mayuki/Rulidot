using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>The kernel's saved assembly precompiled to native code (ReadyToRun).</summary>
public class PrecompiledKernelTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Interpreted (no code is made for the guest's code): the kernel's own code takes the larger part of the time
    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m; echo $(( 123456789 * 987 % 1000003 ))";

    /// <summary>The precompiled image, built when it is not cached; skips when crossgen2 cannot be had here.</summary>
    private static async Task<string> PrecompileOrSkipAsync(string assembly)
    {
        try
        {
            return await KernelPrecompiler.PrecompileAsync(assembly, cancellationToken: Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or PlatformNotSupportedException or FileNotFoundException)
        {
            Assert.Skip($"the kernel cannot be precompiled here: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// crossgen2 compiles no method that asks for aggressive optimization, and a saved assembly can ask for it on
    /// functions that are the JIT's to compile once: the copy that is precompiled asks for it on none of them, and is otherwise
    /// the same file. It still asks for it on the methods that say they are the JIT's alone (the interpreter's forms,
    /// whose code in an image is slower and stays: KernelPrecompiler.JitOnly), which are then not in the image.
    /// </summary>
    [Fact]
    public void TheCopyThatIsPrecompiledAsksForNoAggressiveOptimization()
    {
        string saved = KernelAssembly.GetPath(TestKernels.FindOrSkip());
        string copy = Path.Combine(Path.GetTempPath(), $"rulidot-test-{Guid.NewGuid():N}.dll");
        try
        {
            File.Copy(saved, copy);
            static string[] Asking(string path)
            {
                using var pe = new PEReader(File.OpenRead(path));
                var md = pe.GetMetadataReader();
                return [.. md.MethodDefinitions.Select(md.GetMethodDefinition)
                    .Where(m => (m.ImplAttributes & MethodImplAttributes.AggressiveOptimization) != 0)
                    .Select(m => md.GetString(m.Name))];
            }
            // (the methods that say they are the JIT's alone: the interpreter's forms, which the kernel's CPU in the
            // saved assembly has, and what they share)
            static string[] JitOnly(string path)
            {
                using var pe = new PEReader(File.OpenRead(path));
                var md = pe.GetMetadataReader();
                return [.. md.MethodDefinitions.Select(md.GetMethodDefinition)
                    .Where(m => m.GetCustomAttributes().Any(a => md.GetCustomAttribute(a).Constructor is { Kind: HandleKind.MethodDefinition } c
                        && md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)c).GetDeclaringType()) is var t
                        && $"{md.GetString(t.Namespace)}.{md.GetString(t.Name)}" == KernelPrecompiler.JitOnly))
                    .Select(m => md.GetString(m.Name))];
            }
            var before = Asking(copy);
            var kept = JitOnly(copy);
            // (the repository's saved assembly holds the kernel's CPU, and its interpreter's forms)
            Assert.Contains("Form_Ld64", kept);
            Assert.Contains("GoOn", kept);
            Assert.All(kept, name => Assert.Contains(name, before));
            Assert.Equal(before.Length - kept.Length, KernelPrecompiler.ClearAggressiveOptimization(copy));
            Assert.Equal(kept.Order(), Asking(copy).Order());
            Assert.Equal(new FileInfo(saved).Length, new FileInfo(copy).Length);
            // Nothing else of the file changed: the flag is one bit of each of those methods' rows
            byte[] a = File.ReadAllBytes(saved), b = File.ReadAllBytes(copy);
            int bits = 0;
            for (int at = 0; at < a.Length; at++) bits += int.PopCount(a[at] ^ b[at]);
            Assert.Equal(before.Length - kept.Length, bits);
            Assert.Equal(0, KernelPrecompiler.ClearAggressiveOptimization(copy));
        }
        finally
        {
            File.Delete(copy);
        }
    }

    [Fact]
    public async Task ThePrecompiledKernelComputesWhatTheSavedOneComputes()
    {
        string assembly = KernelAssembly.GetPath(TestKernels.FindOrSkip());
        string image = await PrecompileOrSkipAsync(assembly);
        foreach (string loaded in new[] { assembly, image })
        {
            await using var m = BootedMachine.CreateOrSkip(o => o with { Precompile = loaded == image, CpuEngine = GuestCpuEngine.Interpreter });
            Assert.Contains(AppDomain.CurrentDomain.GetAssemblies(), a => !a.IsDynamic && a.Location == loaded);
            await m.StartAsync(Token);
            var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
            Assert.Equal((0, "9004500500\naarch64\n485190\n"), (r.ExitCode, r.StandardOutput));
        }
    }

    [Fact]
    public async Task ImagesAreCachedPerKernel()
    {
        string assembly = KernelAssembly.GetPath(TestKernels.FindOrSkip());
        string image = await PrecompileOrSkipAsync(assembly);

        Assert.Equal(image, KernelPrecompiler.GetImagePath(assembly));
        Assert.Equal(image, KernelPrecompiler.FindCached(assembly));
        Assert.Equal(image, await KernelPrecompiler.PrecompileAsync(assembly, cancellationToken: Token)); // cached: no rebuild
        var elsewhere = new KernelPrecompilerOptions { CacheDirectory = Path.Combine(Path.GetTempPath(), $"rulidot-test-{Guid.NewGuid():N}") };
        Assert.Null(KernelPrecompiler.FindCached(assembly, elsewhere));
        Assert.StartsWith(Path.Combine(elsewhere.CacheDirectory, "kernels"), KernelPrecompiler.GetImagePath(assembly, elsewhere));
        string smp = KernelAssembly.GetSmpPath(assembly);
        if (File.Exists(smp)) Assert.NotEqual(image, KernelPrecompiler.GetImagePath(smp));
    }

    [Fact]
    public async Task AFileThatIsNoKernelsAssemblyHasNoImage()
    {
        string bogus = Path.Combine(Path.GetTempPath(), $"rulidot-test-{Guid.NewGuid():N}.cil.dll");
        await File.WriteAllTextAsync(bogus, "not an assembly", Token);
        try
        {
            Assert.Null(KernelPrecompiler.FindCached(bogus));
            Assert.Throws<InvalidDataException>(() => KernelPrecompiler.GetImagePath(bogus));
            await Assert.ThrowsAsync<InvalidDataException>(() => KernelPrecompiler.PrecompileAsync(bogus, cancellationToken: Token));
        }
        finally
        {
            File.Delete(bogus);
        }
    }

    [Fact]
    public async Task AnUnusableImageGivesWayToTheSavedAssembly()
    {
        string assembly = KernelAssembly.GetPath(TestKernels.FindOrSkip());
        var cache = Directory.CreateTempSubdirectory("rulidot-test-");
        try
        {
            var options = new KernelPrecompilerOptions { CacheDirectory = cache.FullName };
            string image = KernelPrecompiler.GetImagePath(assembly, options);
            Directory.CreateDirectory(Path.GetDirectoryName(image)!);
            await File.WriteAllTextAsync(image, "not an assembly", Token);
            var log = new List<string>();
            await using var m = LinuxMachine.Create(new LinuxMachineOptions
            {
                KernelPath = assembly, MemoryMiB = 128, Precompile = true, PrecompilerOptions = options,
                Log = message => { lock (log) log.Add(message); },
            });
            lock (log) Assert.Contains(log, message => message.Contains("cannot be used"));
            await m.StartAsync(Token);
            Assert.Equal(0, (await m.ExecuteAsync("true", cancellationToken: Token)).ExitCode);
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }
}
