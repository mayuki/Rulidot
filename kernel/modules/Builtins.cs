// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;

namespace Rulidot.Kernel.Modules;

/// <summary>A read-only file at the root of procfs. Linux handles opening, seeking and partial reads.</summary>
public sealed record ProcFile(string Name, ProcShow Show);

/// <summary>Write up to <see cref="ProcImports.Capacity"/> bytes and return the count or a negative Linux errno.</summary>
public delegate int ProcShow(Span<byte> output, long monotonicNanoseconds);

public static class Builtins
{
    // The linker assigns each entry a Linux show callback. Keep this list and its callbacks stateless.
    public static ReadOnlySpan<ProcFile> Files => s_files;
    private static readonly ProcFile[] s_files =
    [
        new("rulidot_hello", Hello),
        new("rulidot_clock", Clock),
    ];

    private static int Hello(Span<byte> output, long monotonicNanoseconds)
    {
        ReadOnlySpan<byte> message = "Hello from a C# kernel module!\n"u8;
        message.CopyTo(output);
        return message.Length;
    }

    private static int Clock(Span<byte> output, long monotonicNanoseconds)
        => System.Text.Unicode.Utf8.TryWrite(output, CultureInfo.InvariantCulture, $"monotonic_ns {monotonicNanoseconds}\n", out int written)
            ? written : -28; // ENOSPC
}
