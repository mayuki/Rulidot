// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Rulidot.GuestCpu;

// The guest's x86-64 code, unchanged, on an x64 host without a hypervisor (X64Machine.cs, docs/x64-native.md): a task
// that its loader has made one of x86-64 is run by the CPU's machine for such code, and not by the engine.
public sealed unsafe partial class KernelCpu
{
    private sealed partial class Core
    {
        private X64Machine? _x64;
        private string? _x64Not;

        /// <summary>The machine for x86-64 code, made the first time it is asked for; null where this process can have none (and why is said once).</summary>
        private X64Machine? X64()
        {
            if (_x64 is not null || _x64Not is not null) return _x64;
            _x64 = X64Machine.TryCreate(this, _mem, _memSize, out _x64Not);
            if (_x64 is null) Console.Error.WriteLine($"[host] cpu: no x86-64 code here: {_x64Not}");
            return _x64;
        }

        /// <summary>kw_run of a task of x86-64's.</summary>
        private int RunX64(byte* cpu, ulong* regs, long regsAddress)
        {
            if (X64() is not { } x64)
            {
                // (a task of x86-64's from a snapshot of a process that could have them): it cannot go on
                return Event(cpu, EventIllegal, 0, regs[32], X64Machine.SwitchWord);
            }
            return x64.Run(cpu, regs, regsAddress);
        }

        /// <summary>What the machine for x86-64 code did, for the log.</summary>
        public string? X64Report => _x64?.Report();

        public void DisposeX64() => _x64?.Dispose();
    }
}
