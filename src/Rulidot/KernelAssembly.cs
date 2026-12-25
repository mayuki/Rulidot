using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot;

/// <summary>Whether a kernel's assembly can be run (<see cref="KernelAssembly.Check"/>).</summary>
public enum KernelAssemblyStatus
{
    /// <summary>It was made of the sources of this build of Rulidot.</summary>
    Current,
    /// <summary>There is no such file.</summary>
    Missing,
    /// <summary>The file is not a kernel's saved assembly.</summary>
    Invalid,
    /// <summary>It was made of other sources of Rulidot.Runtime, or of the kernel's CPU or drivers in C#: eng/update-kernel makes it again.</summary>
    Stale,
}

/// <summary>
/// The kernel as a machine runs it: the CIL that Rilica compiles Linux to from LLVM bitcode (<c>eng/update-kernel</c>),
/// in an assembly with the kernel's C# parts (its CPU for guest code, its drivers) and all that a start takes of a kernel
/// beside its code: the initramfs, the command line, the data disk's template. The repository's is
/// <c>kernel/unkernel.cil.dll</c>. The kernel for several CPUs (<see cref="LinuxMachineOptions.Cpus"/>) has an assembly
/// of its own, <c>kernel/unkernel.smp.cil.dll</c>, whose code takes its instance's state as an object: every CPU is an
/// instance of the kernel, and all of a machine's CPUs run the one load of the assembly.
/// </summary>
/// <remarks>
/// <para>
/// The assembly is made for the sources of Rulidot.Runtime, which its code is written against
/// (<see cref="Runtime.Execution.SavedAssembly.RuntimeSourceHash"/>), and holds the C# parts as of their sources
/// (<see cref="CpuSources"/>). A change to any of these makes the assembly stale, and a stale one is not run:
/// eng/update-kernel makes it again.
/// </para>
/// <para>
/// It is the CIL only, portable across operating systems, architectures and runtime versions; the native code of
/// <see cref="KernelPrecompiler"/> is built from it on the machine that runs it.
/// </para>
/// <para>
/// The assembly is a translation of the kernel (Linux, the base initramfs): it is under the kernel's license,
/// GPL-2.0. See THIRD-PARTY.md.
/// </para>
/// </remarks>
public static class KernelAssembly
{
    /// <summary>What the name of a kernel's assembly ends with.</summary>
    public const string Extension = ".cil.dll";

    /// <summary>What the name of an SMP kernel's assembly ends with, beside the kernel's.</summary>
    public const string SmpExtension = ".smp" + Extension;

    internal const string DefaultFileName = "unkernel" + Extension;

    internal static bool IsWebAssembly(string kernelPath) => kernelPath.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase);

    /// <summary>The assembly of a kernel (<see cref="LinuxMachineOptions.KernelPath"/>): the path itself, or with <see cref="Extension"/> where it has none (<c>kernel/unkernel</c>).</summary>
    /// <exception cref="NotSupportedException">The path is a WebAssembly file's.</exception>
    public static string GetPath(string kernelPath)
        => IsWebAssembly(kernelPath)
            ? throw new NotSupportedException($"{kernelPath} is a WebAssembly file, which Rulidot does not run: a kernel is an assembly that Rilica compiled (kernel/{DefaultFileName}; eng/build-kernel.sh and eng/update-kernel make one)")
            : kernelPath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? kernelPath : kernelPath + Extension;

    /// <summary>The assembly of the SMP kernel beside a kernel: <c>kernel/unkernel.cil.dll</c> → <c>kernel/unkernel.smp.cil.dll</c>.</summary>
    /// <exception cref="NotSupportedException">The path is a WebAssembly file's.</exception>
    public static string GetSmpPath(string kernelPath) => GetPath(kernelPath)[..^Extension.Length] + SmpExtension;

    /// <summary>Whether the assembly at <paramref name="assemblyPath"/> can be run by this build of Rulidot.</summary>
    public static KernelAssemblyStatus Check(string assemblyPath)
    {
        if (!File.Exists(assemblyPath)) return KernelAssemblyStatus.Missing;
        var read = Read(assemblyPath);
        return read.Info is not { } info ? KernelAssemblyStatus.Invalid
            : info.IsCurrent && KernelSources.WhyStale(read.CpuSources, read.ModuleSources) is null ? KernelAssemblyStatus.Current
            : KernelAssemblyStatus.Stale;
    }

    /// <summary>What identifies the kernel in the assembly at <paramref name="assemblyPath"/> and the runtime it was made for (<see cref="SavedAssembly.GetId"/>); null for a file that is no saved assembly.</summary>
    internal static string? IdOf(string assemblyPath) => Read(assemblyPath).Info?.Id;

    /// <summary>
    /// The kernel's CPU for guest code in a kernel's assembly: the hash of the sources it was built from (kernel/cpu; the
    /// constant <c>SourceHash</c> of its type), read without loading the file. Null: the assembly holds none.
    /// </summary>
    public static string? CpuSources(string assemblyPath) => Read(assemblyPath).CpuSources;

    /// <summary>The same of the kernel's drivers (kernel/modules).</summary>
    internal static string? ModuleSources(string assemblyPath) => Read(assemblyPath).ModuleSources;

    // What a saved assembly's metadata says, by the file as it is (its path, length and time): a machine's start
    // asks several times over, and a process starts machine after machine of one file
    private readonly record struct Metadata(SavedAssemblyInfo? Info, string? CpuSources, string? ModuleSources);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Metadata> s_read = new();

    private static Metadata Read(string assemblyPath)
    {
        var file = new FileInfo(assemblyPath);
        if (!file.Exists) return default;
        string key = KeyOf(file);
        if (s_read.TryGetValue(key, out var read)) return read;
        var (cpu, modules) = ReadSources(assemblyPath);
        read = new Metadata(SavedAssembly.ReadInfo(assemblyPath), cpu, modules);
        return Remember(key, read);
    }

    private static string KeyOf(FileInfo file) => $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";

    private static Metadata Remember(string key, Metadata read)
    {
        if (s_read.Count >= 16) s_read.Clear();
        return s_read[key] = read;
    }

    /// <summary>
    /// What the saved assembly's metadata says, taken from a note in <paramref name="directory"/> where an earlier
    /// process left one for the file as it is (its path, length and time), and left there for the next process where
    /// it has to be read. A process that runs the precompiled kernel asks what the saved assembly says only to
    /// name the image (which kernel is it, which modules are in it), and reading that from a 12 MB assembly's metadata is
    /// the first use of the metadata reader in the process: 25 to 40 ms of a start that takes 250, for a few values.
    /// The note is trusted as the process's own memory of the file is: by the file's path, length and time. An
    /// image that was found by a note that is wrong is still not run for another runtime: it carries what it
    /// was compiled for (<see cref="SavedAssembly.Load"/>).
    /// </summary>
    internal static void Prime(string assemblyPath, string directory)
    {
        var file = new FileInfo(assemblyPath);
        if (!file.Exists) return;
        string key = KeyOf(file);
        if (s_read.ContainsKey(key)) return;
        string note = Path.Combine(directory, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
        try
        {
            // The key in full, then the ID, the runtime it is for and the parts' sources ("" for none)
            if (File.Exists(note) && File.ReadAllLines(note) is [NoteVersion, var noted, { Length: > 0 } id, { Length: > 0 } runtime, var cpu, var modules] && noted == key)
            {
                Remember(key, new Metadata(new SavedAssemblyInfo(id, runtime), cpu.Length > 0 ? cpu : null, modules.Length > 0 ? modules : null));
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var read = Read(assemblyPath);
        if (read.Info is not { } info) return;
        try
        {
            Directory.CreateDirectory(directory);
            string temp = $"{note}.{Environment.ProcessId}.tmp";
            File.WriteAllLines(temp, [NoteVersion, key, info.Id, info.RuntimeSourceHash, read.CpuSources ?? "", read.ModuleSources ?? ""]);
            File.Move(temp, note, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const string NoteVersion = "rulidot saved assembly 4";

    private static (string? Cpu, string? Modules) ReadSources(string assemblyPath)
    {
        try
        {
            using var file = File.OpenRead(assemblyPath);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return default;
            var md = pe.GetMetadataReader();
            string? cpu = null, modules = null;
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                bool isCpu = Is(type, KernelSources.CpuType);
                if (!isCpu && !Is(type, KernelSources.ModulesType)) continue;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if (!md.StringComparer.Equals(field.Name, KernelSources.HashField) || field.GetDefaultValue().IsNil) continue;
                    var blob = md.GetBlobReader(md.GetConstant(field.GetDefaultValue()).Value);
                    if (isCpu) cpu = blob.ReadUTF16(blob.Length);
                    else modules = blob.ReadUTF16(blob.Length);
                    break;
                }
            }
            return (cpu, modules);

            bool Is(TypeDefinition type, string fullName)
            {
                int dot = fullName.LastIndexOf('.');
                return md.StringComparer.Equals(type.Name, fullName[(dot + 1)..]) && md.StringComparer.Equals(type.Namespace, fullName[..dot]);
            }
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
