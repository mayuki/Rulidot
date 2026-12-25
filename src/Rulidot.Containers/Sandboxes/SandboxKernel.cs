using System.Globalization;
using Rulidot.Host;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// What the containers take of the kernel their machines run, by its path (<see cref="LinuxMachine.FindKernel"/>): the
/// kernel's that is linked into the application (Native AOT), or that of the saved assembly there. The templates and
/// the grown disks are told apart by its identity, and the data disk's template and the kernel's release are its
/// module's.
/// </summary>
internal static class SandboxKernel
{
    /// <summary>
    /// What tells this kernel from another for what is made of it and kept (templates, grown disks): the linked kernel
    /// by what it was compiled from, a saved assembly by its path, length and time.
    /// </summary>
    public static string Identity(string kernelPath)
    {
        if (KernelHost.LinkedModule() is { } linked) return "linked|" + SavedAssembly.GetId(linked);
        var file = new FileInfo(KernelAssembly.GetPath(kernelPath));
        return file.Exists ? string.Create(CultureInfo.InvariantCulture, $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}") : file.FullName;
    }

    /// <summary>The kernel's module, for its sections and data: the linked kernel's, or the saved assembly's.</summary>
    /// <exception cref="FileNotFoundException">There is neither a linked kernel nor a saved assembly.</exception>
    /// <exception cref="InvalidDataException">The saved assembly is not this build's.</exception>
    public static WasmModule Module(string kernelPath) => KernelHost.LinkedModule() ?? KernelHost.OpenModule(KernelAssembly.GetPath(kernelPath));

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
            foreach (var segment in Module(kernelPath).Data)
                if (ReleaseIn(segment.Data.Span) is { } release) return release;
            return null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or WasmFormatException)
        {
            return null;
        }
    }

    /// <summary>The release in a segment of a kernel's data, or null.</summary>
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
