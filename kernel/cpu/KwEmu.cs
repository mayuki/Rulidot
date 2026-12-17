// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot.GuestCpu;

/// <summary>
/// The kernel's imports of the module "kw_emu" (kernel/cpu/kw_emu.c: the functions of the contract with the
/// kernel's CPU, include/kw_emu.h), as the kernel's own code calls them where the kernel's assembly holds this
/// type: each a static method of the import's name and signature (the kernel's pointers and 64-bit values are
/// long, its 32-bit values int), which the kernel's compiled functions call with nothing in between.
/// </summary>
/// <remarks>
/// The kernel's state is static fields of its assembly, one instance of the kernel to a load of the assembly, and
/// so is this: the calls go to the one seat of this load (<see cref="KernelCpu.Seat"/>), made at the first of them.
/// (An SMP kernel's code is one for all its instances, each with its state in an object: there the calls go to
/// each instance's <see cref="Part"/>.)
/// Nobody outside the kernel makes or configures it. The kernel's host speaks with the kernel's CPU through the
/// kernel, by the kernel's exports kw_emu_option, kw_emu_text and kw_emu_close (kernel/cpu/kw_emu.c), which are
/// calls of the imports kw_option, kw_text and kw_close here.
/// </remarks>
/// <remarks>
/// A host that runs kernels has no name of this assembly's in it. Where the kernel's assembly holds this type, the
/// assembly itself says which type its imports of the module are calls of, and a host asks the type only what it
/// must know before it loads a kernel: <see cref="IsSupported"/>, <see cref="Unsupported"/> and
/// <see cref="SourceHash"/>. Where the kernel is compiled when it starts and this is of an assembly beside the
/// application, that assembly names the type (its metadata "Rulidot.ImportProvider": the module, "=", this
/// type), and a host also asks it for the imports' functions and gives it the instance's memory
/// (<see cref="Open"/>), which the kernel's code and state do there in the kernel's own assembly.
/// </remarks>
public static class KwEmu
{
    internal static KernelCpu.Seat? Seat;

    /// <summary>Whether this process can have the CPU.</summary>
    public static bool IsSupported => KernelCpu.IsSupported;

    /// <summary>Why not, for a log.</summary>
    public static string Unsupported => KernelCpu.Unsupported;

    /// <summary>A hash of the sources this was built from: two of these with the same are the same.</summary>
    public const string SourceHash = KernelCpu.SourceHash;

    /// <summary>
    /// For one instance of a kernel whose assembly does not hold this type, made before the instance: the
    /// functions of its imports of the module, and where its memory is said.
    /// </summary>
    public static Part Open() => new();

    /// <summary>
    /// The CPU of one instance of a kernel that does not have the one seat of this load: of a kernel that is
    /// another assembly's, as a host binds it (<see cref="Imports"/>), and of a kernel whose code is one for
    /// several instances (an SMP kernel's, which keeps each instance's state in an object and not in static
    /// fields). That code, where the kernel's assembly holds this type, calls the imports as the methods below
    /// on its instance's object of this, which the instantiation gets from <see cref="Open"/>.
    /// </summary>
    public sealed class Part
    {
        private readonly KernelCpu.Seat _seat = new();

        internal Part()
        {
        }

        /// <summary>The instantiated kernel's memory.</summary>
        public void Attach(nint memory, ulong size) => _seat.Attach(memory, size);

        /// <summary>The functions of the imports, by their names.</summary>
        public IReadOnlyDictionary<string, Delegate> Imports => _seat.Imports;

#pragma warning disable IDE1006 // (the names are the kernel's)
        public void kw_cpu_init(long cpu, long size, int abi) => _seat.CpuInit(cpu, size, abi);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public int kw_run(long cpu, long regs) => _seat.Run(cpu, regs);
        public void kw_set_pgd(long cpu, long pgd) => _seat.SetPgd(cpu, pgd);
        public void kw_flush_tlb_all(long cpu) => _seat.FlushAll(cpu);
        public void kw_flush_tlb_range(long cpu, long start, long end) => _seat.FlushRange(cpu, start, end);
        public void kw_flush_icache(long cpu, long phys, long size) => _seat.FlushIcache(cpu, phys, size);
        public void kw_clear_reservation(long cpu) => _seat.ClearReservation(cpu);
        public long kw_isa_supported() => KernelCpu.Seat.IsaSupported();
        public long kw_set_isa(long cpu, long isa) => _seat.SetIsa(cpu, isa);
        public void kw_host_reset(long cpu) => _seat.Reset(cpu);
        public int kw_counter_is_clock(long cpu) => _seat.CounterIsClock(cpu);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public int kw_crc32c(int crc, long p, long length) => _seat.Crc32c(crc, p, length);
        public int kw_option(long words, long size) => _seat.Option(words, size);
        public int kw_text(int kind, int index, long words, long size) => _seat.Text(kind, index, words, size);
        public void kw_close() => _seat.Close();
#pragma warning restore IDE1006
    }

    private static KernelCpu.Seat Here => Seat ??= new();

#pragma warning disable IDE1006 // (the names are the kernel's)
    public static void kw_cpu_init(long cpu, long size, int abi) => Here.CpuInit(cpu, size, abi);
    public static int kw_run(long cpu, long regs) => Here.Run(cpu, regs);
    public static void kw_set_pgd(long cpu, long pgd) => Here.SetPgd(cpu, pgd);
    public static void kw_flush_tlb_all(long cpu) => Here.FlushAll(cpu);
    public static void kw_flush_tlb_range(long cpu, long start, long end) => Here.FlushRange(cpu, start, end);
    public static void kw_flush_icache(long cpu, long phys, long size) => Here.FlushIcache(cpu, phys, size);
    public static void kw_clear_reservation(long cpu) => Here.ClearReservation(cpu);
    public static long kw_isa_supported() => KernelCpu.Seat.IsaSupported();
    public static long kw_set_isa(long cpu, long isa) => Here.SetIsa(cpu, isa);
    public static void kw_host_reset(long cpu) => Here.Reset(cpu);
    public static int kw_counter_is_clock(long cpu) => Here.CounterIsClock(cpu);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int kw_crc32c(int crc, long p, long length) => Here.Crc32c(crc, p, length);
    public static int kw_option(long words, long size) => Here.Option(words, size);
    public static int kw_text(int kind, int index, long words, long size) => Here.Text(kind, index, words, size);
    public static void kw_close()
    {
        Seat?.Close();
        Seat = null;
    }
#pragma warning restore IDE1006
}
