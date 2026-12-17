// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Rulidot.GuestCpu;

/// <summary>
/// CRC-32C for the kernel (kw_crc32c of the contract, include/kw_emu.h): the checksum of the CPU's CRC32C
/// instructions, Castagnoli's polynomial, over bytes of the kernel's memory, continued from a value as those
/// instructions continue it (no inversion before or after: lib/crc's <c>crc32c()</c>).
/// </summary>
/// <remarks>
/// The kernel is Wasm, which has no such instruction, and Linux's generic code takes a byte at a time by a table;
/// ext4 and jbd2 put every block of metadata through it (docs/guest-cpu-engine.md, The kernel's CRC-32C). Here it
/// is the runtime's own (<see cref="BitOperations.Crc32C(uint, ulong)"/>): the host's instruction where it has one,
/// SSE4.2's on x64 and the CRC32 extension's on arm64, eight bytes at a time, and a table elsewhere. Written from
/// what the checksum is, with nothing of the kernel's code.
/// </remarks>
internal static unsafe class Crc32c
{
    /// <summary>The checksum of length bytes at p, continued from crc.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Update(uint crc, byte* p, ulong length)
    {
        // (the host reads eight bytes wherever they are; the guest's memory is little-endian, as every host is)
        for (; length >= 32; p += 32, length -= 32)
        {
            crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(p));
            crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(p + 8));
            crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(p + 16));
            crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(p + 24));
        }
        for (; length >= 8; p += 8, length -= 8) crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ulong>(p));
        if ((length & 4) != 0) { crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<uint>(p)); p += 4; }
        if ((length & 2) != 0) { crc = BitOperations.Crc32C(crc, Unsafe.ReadUnaligned<ushort>(p)); p += 2; }
        if ((length & 1) != 0) crc = BitOperations.Crc32C(crc, *p);
        return crc;
    }
}
