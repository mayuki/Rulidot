using System.Globalization;
using Rulidot.Host;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// What the containers take of the kernel their machines run, by its path (<see cref="LinuxMachine.FindKernel"/>):
/// the kernel file's, or, in an application that has the kernel linked into it with its module (Native AOT) and no
/// kernel file, the linked kernel's, at the path where the file would be. A machine of that path runs the linked
/// kernel, and the containers need nothing of a file: the templates and the grown disks are told apart by the
/// linked kernel's identity, and the data disk's template and the kernel's release are its module's.
/// </summary>
internal static class SandboxKernel
{
    /// <summary>
    /// What tells this kernel from another for what is made of it and kept (templates, grown disks): a kernel file by
    /// its path, length and time; without one, the linked kernel by what it was compiled from, or the saved assembly
    /// beside where the file would be by its own path, length and time.
    /// </summary>
    public static string Identity(string kernelPath)
    {
        var file = new FileInfo(kernelPath);
        if (file.Exists) return Of(file);
        if (KernelHost.LinkedModule() is { } linked) return "linked|" + WasmCompiler.GetIdentity(linked).CompilationId;
        var saved = new FileInfo(KernelAssembly.GetPath(kernelPath));
        return saved.Exists ? Of(saved) : file.FullName;

        static string Of(FileInfo file) => string.Create(CultureInfo.InvariantCulture, $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
    }

    /// <summary>
    /// The kernel's module, for its sections and data (not its code): the kernel file's, read as its parts are asked
    /// for, or without one the module the linked kernel keeps.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is neither a kernel file nor a linked kernel.</exception>
    public static WasmModule Module(string kernelPath)
        => !File.Exists(kernelPath) && KernelHost.LinkedModule() is { } linked ? linked : WasmModule.OpenFile(kernelPath);

    /// <summary>
    /// The kernel's release (what <c>uname -r</c> says in its machines), from the banner in its data: "Linux version
    /// 7.3.8+ (builder) ..." is there, with the "Linux version %s" format beside it. Null when there is no kernel or
    /// no banner.
    /// </summary>
    public static string? Release(string? kernelPath)
    {
        if (kernelPath is null) return null;
        try
        {
            if (File.Exists(kernelPath)) return ReleaseIn(File.ReadAllBytes(kernelPath));
            if (KernelHost.LinkedModule() is not { } linked) return null;
            foreach (var segment in linked.Data)
                if (ReleaseIn(segment.Data.Span) is { } release) return release;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WasmFormatException)
        {
            return null;
        }
    }

    /// <summary>The release in a kernel's bytes (its file's, or a segment of its data), or null.</summary>
    internal static string? ReleaseIn(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> banner = "Linux version "u8;
        var rest = data;
        while (rest.IndexOf(banner) is var at and >= 0)
        {
            rest = rest[(at + banner.Length)..];
            int end = rest.IndexOfAny((byte)' ', (byte)0);
            if (end > 0 && rest[0] != (byte)'%' && end < 64) return System.Text.Encoding.ASCII.GetString(rest[..end]);
        }
        return null;
    }
}
