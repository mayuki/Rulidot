// What the Windows Hypervisor Platform costs on an arm64 host, for running a guest's AArch64 code in a virtual
// machine instead of translating it (README.md; docs/guest-cpu-engine.md, "Or nothing translated").
//
//   whp-arm64 [--quick] [--only NAME,...] [--pin VCPU,HOST[,VCPU2,HOST2]] [--on PROCESSOR,...]
//             [--qos high|eco|windows]
//
// NAME: info probe hvc mmio regs s2 touch sysreg svc fault spin syscall cancel kick timer broadcast tlbi compute
// --pin: the logical processors of the first virtual processor's thread and of the host thread that talks to it, and
//        of the second's
// --qos: whether Windows may slow the process to save power (default high: it may not)
// --on:  the logical processors that compute runs on, one after another (default: one in four)
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WhpArm64;
using static WhpArm64.Native;

if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
{
    Console.Error.WriteLine(RuntimeInformation.OSArchitecture == Architecture.Arm64
        ? "This is an x64 process on Windows on Arm: run the win-arm64 build."
        : "This measures the Windows Hypervisor Platform on Windows on Arm; this host is " + RuntimeInformation.OSArchitecture + ".");
    return 2;
}

var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
bool quick = false;
string qos = "high";
int[] pin = [-1, -1, -1, -1];
int[] on = [.. Enumerable.Range(0, Environment.ProcessorCount).Where(i => i % 4 == 1)];
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--quick": quick = true; break;
        case "--only": only.UnionWith(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries)); break;
        case "--pin":
            args[++i].Split(',').Select(int.Parse).ToArray().CopyTo(pin, 0);
            break;
        case "--qos": qos = args[++i]; break;
        case "--on": on = [.. args[++i].Split(',').Select(int.Parse)]; break;
        default:
            Console.Error.WriteLine($"unknown option {args[i]}");
            return 2;
    }
}

if (!SetQos(qos)) Console.WriteLine($"the process's quality of service could not be set to {qos}");
var bench = new Bench(quick, pin, on);
return bench.Main(only);

namespace WhpArm64
{
    internal sealed unsafe class Bench(bool quick, int[] pin, int[] on)
    {
        private Machine _m = null!;
        private Vcpu _v = null!;      // the first processor, which everything but tlbi and "two at once" is about
        private ulong _freq;          // CNTFRQ_EL0
        private readonly List<(string Name, string Value, string Detail)> _results = [];
        private readonly List<(string Name, ulong Fid, int Entry, int Insn, bool Step)> _exitingCalls = [];
        private bool _psciByHvc;
        private string? _doing;       // what a measurement of several parts is at, for the report of a failure
        private readonly int _scale = quick ? 10 : 1;

        public int Main(HashSet<string> only)
        {
            Environment();
            if (!Capabilities()) return 1;
            try
            {
                _m = new Machine();
                _v = _m.First;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"The partition could not be made: {ex.Message}");
                return 1;
            }
            foreach (var n in _m.Notes) Console.WriteLine($"  note: {n}");
            Console.WriteLine($"  large pages: {_m.LargeNote}");
            Console.WriteLine();

            (string Name, Action Run)[] tests =
            [
                ("info", Info),
                ("probe", Probes),
                ("hvc", HvcLoops),
                ("mmio", MmioExits),
                ("regs", Registers),
                ("s2", Stage2Faults),
                ("touch", FirstTouches),
                ("sysreg", SystemRegisters),
                ("svc", NullSyscalls),
                ("fault", GuestFaults),
                ("spin", SpinRoundTrips),
                ("syscall", SyscallsToHost),
                ("cancel", CancelLatency),
                ("kick", Kicks),
                ("timer", TimerInterrupts),
                ("broadcast", Broadcasts),
                ("tlbi", TlbInvalidations),
                ("compute", Compute),
            ];
            if (only.Contains("hvc")) only.Add("probe");
            int failed = 0;
            foreach (var (name, run) in tests)
            {
                if (only.Count > 0 && !only.Contains(name) && name != "info") continue;
                Console.WriteLine($"== {name}");
                _doing = null;
                try
                {
                    run();
                }
                catch (Exception ex)
                {
                    failed++;
                    string doing = _doing is null ? "" : $" ({_doing})";
                    Console.WriteLine($"  FAILED{doing}: {ex.GetType().Name}: {ex.Message}");
                    _results.Add((name, "failed", ex.Message + doing));
                    if (name == "info") break;
                    // A processor that was stopped in the middle may not run again: the next measurement has new ones
                    _m.Dispose();
                    _m = new Machine();
                    _v = _m.First;
                }
                Console.WriteLine();
            }

            Console.WriteLine("== summary (paste this back)");
            Console.WriteLine();
            Console.WriteLine("| measurement | result | details |");
            Console.WriteLine("|---|---|---|");
            foreach (var (n, v, d) in _results) Console.WriteLine($"| {n} | {v} | {d} |");
            _m.Dispose();
            return failed == 0 ? 0 : 1;
        }

        // -------------------------------------------------------------------------------------------------------
        // The host

        private static void Environment()
        {
            Console.WriteLine("== host");
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            Console.WriteLine($"  Windows {nt?.GetValue("DisplayVersion")} build {nt?.GetValue("CurrentBuild")}.{nt?.GetValue("UBR")} ({nt?.GetValue("EditionID")})");
            Console.WriteLine($"  {cpu?.GetValue("ProcessorNameString")?.ToString()?.Trim()}, {System.Environment.ProcessorCount} logical processors, {cpu?.GetValue("~MHz")} MHz");
            Console.WriteLine($"  .NET {RuntimeInformation.FrameworkDescription}, Stopwatch {Stopwatch.Frequency} Hz");
            Console.WriteLine();
        }

        private static bool Capabilities()
        {
            Console.WriteLine("== Windows Hypervisor Platform");
            ulong* buf = stackalloc ulong[8];
            uint written;
            int Get(uint code)
            {
                new Span<ulong>(buf, 8).Clear();
                uint w;
                return WHvGetCapability(code, buf, 64, &w);
            }
            try
            {
                if (Get(CapHypervisorPresent) < 0 || (uint)buf[0] == 0)
                {
                    Console.WriteLine("  The hypervisor is not present. Turn on \"Windows Hypervisor Platform\" (Windows features, or");
                    Console.WriteLine("  Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform) and restart.");
                    return false;
                }
            }
            catch (DllNotFoundException)
            {
                Console.WriteLine("  WinHvPlatform.dll is missing: turn on \"Windows Hypervisor Platform\" in Windows features and restart.");
                return false;
            }
            Get(CapFeatures);
            ulong features = buf[0];
            Console.WriteLine($"  features 0x{features:x}{((features & Arm64Support) != 0 ? " (Arm64Support)" : " (no Arm64Support: Windows 11 24H2 26100.3915 or later is needed)")}");
            if (Get(CapExtendedVmExits) >= 0) Console.WriteLine($"  extended exits 0x{buf[0]:x}{((buf[0] & HypercallExit) != 0 ? " (HypercallExit)" : "")}");
            if (Get(CapProcessorVendor) >= 0) Console.WriteLine($"  processor vendor {(uint)buf[0]}");
            if (Get(CapProcessorFeatures) >= 0) Console.WriteLine($"  processor features 0x{buf[0]:x}");
            *(uint*)buf = 2;
            if (WHvGetCapability(CapProcessorFeaturesBanks, buf, 24, &written) >= 0)
                Console.WriteLine($"  processor feature banks 0x{buf[1]:x} 0x{buf[2]:x}");
            if (Get(CapProcessorClockFrequency) >= 0) Console.WriteLine($"  processor clock {buf[0]} Hz");
            if (Get(CapPhysicalAddressWidth) >= 0) Console.WriteLine($"  physical address width {(uint)buf[0]}");
            if (Get(CapGicLpiIntIdBits) >= 0) Console.WriteLine($"  GIC LPI INTID bits {(uint)buf[0]}");
            if (Get(CapMaxSveVectorLength) >= 0) Console.WriteLine($"  SVE vector length {(uint)buf[0]}");
            return true;
        }

        // -------------------------------------------------------------------------------------------------------
        // Measurements

        private void Info()
        {
            _v.Start(Guest.t_info);
            _v.RunToDone(seconds: 10);
            ulong* r = _v.Mailbox + Mb.R0;
            _freq = r[0];
            ulong midr = r[1], mmfr0 = r[3], ctr = r[5];
            Console.WriteLine($"  the guest ran at EL{(r[2] >> 2) & 3} with its MMU on (SCTLR_EL1 0x{r[7]:x})");
            Console.WriteLine($"  CNTFRQ_EL0 {_freq} Hz; MIDR_EL1 0x{midr:x} (implementer 0x{midr >> 24:x2}, part 0x{(midr >> 4) & 0xFFF:x3}); MPIDR_EL1 0x{r[9]:x}");
            Console.WriteLine($"  ID_AA64MMFR0_EL1 0x{mmfr0:x} (PARange {mmfr0 & 15}), MMFR1 0x{r[8]:x}, PFR0 0x{r[4]:x}, ISAR0 0x{r[6]:x}");
            Console.WriteLine($"  CTR_EL0 0x{ctr:x} (IDC {(ctr >> 28) & 1}, DIC {(ctr >> 29) & 1})");
            if (_freq == 0) throw new InvalidOperationException("CNTFRQ_EL0 reads as 0");
            _results.Add(("guest", $"EL{(r[2] >> 2) & 3}", $"CNTFRQ {_freq} Hz, MIDR 0x{midr:x}, CTR 0x{ctr:x}"));
        }

        /// <summary>
        /// What HVC and SMC do from EL1: handled by the hypervisor, passed to this process (an exit), or an exception
        /// in the guest.
        /// </summary>
        private void Probes()
        {
            (string Name, int Entry, int Insn, ulong Fid)[] probes =
            [
                ("HVC #0 PSCI_VERSION", Guest.t_hvc0_loop, Guest.t_hvc0_insn, 0x8400_0000),
                ("HVC #0 SMCCC_VERSION", Guest.t_hvc0_loop, Guest.t_hvc0_insn, 0x8000_0000),
                ("HVC #0 Hyper-V hypercall 0", Guest.t_hvc0_loop, Guest.t_hvc0_insn, 0xC600_0001),
                ("HVC #0 vendor function 0x86000000", Guest.t_hvc0_loop, Guest.t_hvc0_insn, 0x8600_0000),
                ("HVC #1", Guest.t_hvc1_loop, Guest.t_hvc1_insn, 0),
                ("SMC #0 PSCI_VERSION", Guest.t_smc0_loop, Guest.t_smc0_insn, 0x8400_0000),
            ];
            _v.Mailbox[Mb.Skip] = 1;
            try
            {
                foreach (var (name, entry, insn, fid) in probes)
                {
                    _v.Mailbox[Mb.ProbeEsr] = 0;
                    _v.Mailbox[Mb.R0] = 0xDEAD;
                    ulong insnVa = Machine.RamGpa + (ulong)insn;
                    string? exited = null, failed = null;
                    bool step = false;
                    _v.Start(entry, 1, fid);
                    try
                    {
                        _v.RunToDone(e =>
                        {
                            if (e.Reason != ExitHypercall) return false;
                            ulong pc = _v.Get(Pc);
                            exited = $"exit to this process: immediate {e.Immediate}, X0 0x{e.X0:x}; the exit's PC {Rel(e.Pc, insnVa)}, the register {Rel(pc, insnVa)}";
                            step = pc == insnVa;
                            if (step) _v.Set((Pc, insnVa + 4), (X0, 0x5A5A));
                            else _v.Set((X0, 0x5A5A));
                            return true;
                        }, seconds: 5);
                    }
                    catch (Exception ex)
                    {
                        failed = ex.Message;
                    }
                    ulong esr = _v.Mailbox[Mb.ProbeEsr];
                    ulong x0 = _v.Mailbox[Mb.R0];
                    string kind = failed is not null ? "failed" : exited is not null ? "exit" : esr != 0 ? "exception" : "hypervisor";
                    string outcome = failed is not null ? $"{exited} {failed}".Trim()
                        : exited is not null ? $"{exited}; the guest then saw X0 0x{x0:x}"
                        : esr != 0 ? $"an exception in the guest: {Machine.Esr(esr)}"
                        : $"handled by the hypervisor: X0 = 0x{x0:x}";
                    Console.WriteLine($"  {name}: {outcome}");
                    _results.Add(($"probe: {name}", kind, outcome));
                    if (kind == "exit") _exitingCalls.Add((name, fid, entry, insn, step));
                    if (kind == "hypervisor" && fid == 0x8400_0000 && entry == Guest.t_hvc0_loop) _psciByHvc = true;
                }
            }
            finally
            {
                _v.Mailbox[Mb.Skip] = 0;
            }
        }

        private static string Rel(ulong pc, ulong insn) => pc == insn ? "at the HVC/SMC" : pc == insn + 4 ? "past it" : $"0x{pc:x}";

        /// <summary>A call the hypervisor answers itself, and one it passes to this process, many times.</summary>
        private void HvcLoops()
        {
            if (_psciByHvc)
            {
                long n = 200_000 / _scale;
                var (host, guest) = Best(3, () =>
                {
                    _v.Start(Guest.t_hvc0_loop, (ulong)n, 0x8400_0000);
                    return TimeToDone(null);
                });
                Report("HVC answered by the hypervisor (PSCI_VERSION)", guest / n, $"{n} calls; host's clock {Ns(host / n)}");
            }
            else Console.WriteLine("  (no HVC the hypervisor answers itself)");

            foreach (var (name, fid, entry, insn, step) in _exitingCalls)
            {
                long n = 20_000 / _scale;
                ulong insnVa = Machine.RamGpa + (ulong)insn;
                var (host, guest) = Best(3, () =>
                {
                    _v.Start(entry, (ulong)n, fid);
                    return TimeToDone(e =>
                    {
                        if (e.Reason != ExitHypercall) return false;
                        if (step) _v.SetPc(insnVa + 4);
                        return true;
                    });
                });
                Report($"{name}: exit to this process and back", guest / n, $"{n} calls{(step ? ", the PC stepped by this process" : "")}; host's clock {Ns(host / n)}");
            }
        }

        /// <summary>A write to a page the partition does not have: the exit an emulated device costs.</summary>
        private void MmioExits()
        {
            long n = 20_000 / _scale;
            ulong insnVa = Machine.RamGpa + Guest.t_mmio_insn;
            string? pcNote = null;
            var (host, guest) = Best(3, () =>
            {
                _v.Start(Guest.t_mmio_loop, (ulong)n);
                return TimeToDone(e =>
                {
                    if (!e.IsMemory || e.Gpa != Machine.ExitGpa) return false;
                    pcNote ??= $"the exit's PC {(e.Pc == insnVa ? "at the store" : $"0x{e.Pc:x}, not at the store")}, syndrome 0x{e.Syndrome:x}";
                    _v.SetPc(insnVa + 4);
                    return true;
                });
            });
            Report("write to an unmapped page: exit to this process and back", guest / n, $"{n} writes, the PC stepped by this process ({pcNote}); host's clock {Ns(host / n)}");
        }

        /// <summary>What reading and writing the virtual processor's registers costs, as an exit handler does.</summary>
        private void Registers()
        {
            _v.Start(Guest.done);
            _v.RunToDone();
            long n = 20_000 / _scale;
            ulong pc = _v.Get(Pc);
            double set = BestHost(3, () => { for (long i = 0; i < n; i++) _v.SetPc(pc); }) / n;
            double get = BestHost(3, () => { for (long i = 0; i < n; i++) _v.Get(Pc); }) / n;
            uint* names = stackalloc uint[18];
            ulong* values = stackalloc ulong[36];
            for (int i = 0; i < 18; i++) names[i] = X0 + (uint)i;
            nint p = _m.Partition;
            double get18 = BestHost(3, () =>
            {
                for (long i = 0; i < n; i++) Check(WHvGetVirtualProcessorRegisters(p, 0, names, 18, values), "get X0-X17");
            }) / n;
            double set18 = BestHost(3, () =>
            {
                for (long i = 0; i < n; i++) Check(WHvSetVirtualProcessorRegisters(p, 0, names, 18, values), "set X0-X17");
            }) / n;
            Report("set PC", set, $"{n} times, the processor stopped");
            Report("get PC", get, "");
            Report("get X0-X17 at once", get18, "");
            Report("set X0-X17 at once", set18, "");
        }

        /// <summary>A read of a page the partition does not have yet, mapped by this process and read again.</summary>
        private void Stage2Faults()
        {
            const int pages = (int)(Machine.S2Size / 4096);
            int rounds = quick ? 2 : 6;
            double best = double.MaxValue, bestMap = 0, bestUnmap = 0;
            for (int round = 0; round < rounds; round++)
            {
                long u0 = Stopwatch.GetTimestamp();
                int unmapped = _m.UnmapS2();
                double unmap = unmapped == 0 ? 0 : Ns(Stopwatch.GetTimestamp() - u0) / unmapped;
                long mapTicks = 0;
                int faults = 0;
                _v.Start(Guest.t_s2_touch, Machine.S2Gpa, pages);
                long t0 = Stopwatch.GetTimestamp();
                _v.RunToDone(e =>
                {
                    if (!e.IsMemory || !_m.IsS2(e.Gpa)) return false;
                    long m0 = Stopwatch.GetTimestamp();
                    _m.MapS2(e.Gpa);
                    mapTicks += Stopwatch.GetTimestamp() - m0;
                    faults++;
                    return true;
                });
                double total = Ns(Stopwatch.GetTimestamp() - t0);
                if (faults != pages) throw new InvalidOperationException($"{faults} faults for {pages} pages");
                if (round > 0 && total / pages < best)
                {
                    best = total / pages;
                    bestMap = Ns(mapTicks) / pages;
                    bestUnmap = unmap;
                }
            }
            Report("stage 2 fault: exit, map a page, run again", best, $"{pages} pages; the map alone {Ns(bestMap)}, an unmap {Ns(bestUnmap)}");
        }

        /// <summary>
        /// The first read of each page of memory that the partition has had since it was made, which no exit tells of:
        /// memory that the host has written before, and memory that nobody has touched.
        /// </summary>
        private void FirstTouches()
        {
            const ulong half = Machine.BufferSize / 2, pages = half / 4096;
            foreach (var (written, populate) in new[] { (true, 0UL), (false, 0UL), (true, 1UL), (true, 16UL), (true, 512UL), (true, pages), (false, 16UL), (false, pages) })
            {
                _m.Dispose();
                _m = new Machine();
                _v = _m.First;
                _v.Start(Guest.t_info);
                _v.RunToDone();
                if (written) new Span<byte>(_m.Ram + Machine.BufferOff, (int)half).Fill(0x5A);
                string how = written ? "written by the host before" : "touched by nobody";
                if (populate > 0)
                {
                    ulong gpa = Machine.RamGpa + Machine.BufferOff;
                    long t0 = Stopwatch.GetTimestamp();
                    int hr = 0;
                    for (ulong p = 0; p < pages && hr >= 0; p += populate) hr = Populate(_m.Partition, gpa + p * 4096, populate * 4096, write: true);
                    double took = Ns(Stopwatch.GetTimestamp() - t0);
                    if (hr < 0)
                    {
                        Report($"WHvAdviseGpaRange (populate), {populate} pages at once, {how}", double.NaN, $"refused: 0x{hr:x8}");
                        continue;
                    }
                    Report($"WHvAdviseGpaRange (populate), {populate} pages at once, {how}: a page", took / pages, $"{Ns(took / (pages / populate))} a call");
                }
                var times = new List<double>();
                for (int i = 0; i < 2; i++)
                {
                    _v.Start(Guest.t_s2_touch, Machine.RamGpa + Machine.BufferOff, pages);
                    times.Add(TimeToDone(null).Guest / pages);
                }
                Report($"first read of a page in the VM, {how}{(populate > 0 ? ", populated" : "")}", times[0], $"{pages} pages one after another; the second read {Ns(times[1])}");
            }
        }

        /// <summary>The instructions of a way into EL0 and back, one by one: which of them the hypervisor takes shows in the time.</summary>
        private void SystemRegisters()
        {
            string[] what = ["an ISB", "MRS CNTVCT_EL0", "MSR CNTV_CVAL_EL0 (the timer off)", "MSR CNTV_CTL_EL0 (off)", "MSR CNTV_CTL_EL0 on, a deadline far away, and off", "MSR TPIDR_EL0", "MSR FPCR", "MRS TTBR0_EL1", "MRS ICC_IAR1_EL1 with nothing pending", "DMB ISH", "YIELD"];
            ulong n = 100_000UL / (ulong)_scale;
            for (int op = 0; op < what.Length; op++)
            {
                double ns = Best(3, () => { _v.Start(Guest.t_sysreg, n, (ulong)op); return TimeToDone(null); }).Guest / n;
                Report($"{what[op]}, at EL1 in the VM", ns, "");
            }
        }

        /// <summary>SVC from EL0 to the EL1 shim and ERET back, all in the virtual machine.</summary>
        private void NullSyscalls()
        {
            long n = 5_000_000 / _scale;
            var (host, guest) = Best(3, () =>
            {
                _v.Start(Guest.t_svc_loop, (ulong)n);
                return TimeToDone(null);
            });
            Report("SVC from EL0 to EL1 and back in the VM", guest / n, $"{n} calls; host's clock {Ns(host / n)}");
        }

        /// <summary>A data abort from EL0 that the EL1 shim answers by writing a descriptor, all in the virtual machine.</summary>
        private void GuestFaults()
        {
            const int pages = (int)(Machine.FaultSize / 4096);
            int rounds = quick ? 4 : 20;
            double faulting = double.MaxValue, mapped = double.MaxValue;
            for (int round = 0; round < rounds; round++)
            {
                _v.Start(Guest.t_fault_loop, pages, 1);
                _v.RunToDone();
                if (_v.Mailbox[Mb.FCount] != pages) throw new InvalidOperationException($"{_v.Mailbox[Mb.FCount]} faults for {pages} pages");
                faulting = Math.Min(faulting, GuestNs() / pages);
                _v.Start(Guest.t_fault_loop, pages, 0);
                _v.RunToDone();
                if (_v.Mailbox[Mb.FCount] != 0) throw new InvalidOperationException($"{_v.Mailbox[Mb.FCount]} faults on mapped pages");
                mapped = Math.Min(mapped, GuestNs() / pages);
            }
            Report("data abort from EL0 mapped by EL1, in the VM", faulting - mapped, $"{pages} pages a round, best of {rounds}; the read alone {Ns(mapped)}");
        }

        /// <summary>A word through the mailbox to EL1 spinning in the VM and its answer back: no exits.</summary>
        private void SpinRoundTrips()
        {
            long n = 200_000 / _scale;
            ulong* state = _v.Mailbox + Mb.State;
            var results = new List<double>();
            for (int round = 0; round < 3; round++)
            {
                *state = 0;
                _v.Start(Guest.t_spin_loop);
                var vcpu = StartVcpu(() => _v.RunToDone(seconds: 60));
                Pin(pin[1]);
                try
                {
                    Exchange(state, 1, 2, vcpu);    // the first one waits for the processor to start
                    long t0 = Stopwatch.GetTimestamp();
                    for (long i = 0; i < n; i++) Exchange(state, 1, 2, vcpu);
                    results.Add(Ns(Stopwatch.GetTimestamp() - t0) / n);
                }
                finally
                {
                    Volatile.Write(ref *(long*)state, 3);
                    vcpu.Join();
                    Unpin();
                }
                if (vcpu.Error is not null) throw vcpu.Error;
            }
            Report("mailbox round trip, host thread to EL1 spinning in the VM", results.Min(), $"{n} round trips, best of 3: {string.Join(", ", results.Select(r => Ns(r)))}");
        }

        /// <summary>
        /// SVC from EL0, passed by the EL1 shim through the mailbox to a host thread and answered: no exits. With one
        /// processor and its host thread, and with two of each at once.
        /// </summary>
        private void SyscallsToHost()
        {
            long n = 500_000 / _scale;
            var one = new List<double>();
            var two = new List<double>();
            for (int round = 0; round < 5; round++)
            {
                one.AddRange(Round(_m.First));
                two.Add(Round(_m.First, _m.Second!).Max());
            }
            Report("SVC from EL0 answered by a host thread through the mailbox", one.Min(), $"{n} calls, best of 5; median {Ns(Median(one))}");
            Report("the same on two processors at once, a host thread each", two.Min(), $"the slower of the two, best of 5; median {Ns(Median(two))}");

            double[] Round(params Vcpu[] processors)
            {
                var runs = new List<(Vcpu Processor, VcpuThread Vcpu, VcpuThread Host)>();
                using var go = new ManualResetEventSlim();
                foreach (var v in processors)
                {
                    ulong* sys = v.Mailbox + Mb.Sys;
                    *sys = 0;
                    v.Start(Guest.t_svc_host, (ulong)n);
                    int at = (int)v.Index * 2;
                    var vcpu = new VcpuThread(() => { Pin(pin[at]); go.Wait(); v.RunToDone(seconds: 60); });
                    var host = new VcpuThread(() =>
                    {
                        Pin(pin[at + 1]);
                        go.Wait();
                        for (long i = 0; i < n; i++)
                        {
                            Await(sys, 1, vcpu);
                            Volatile.Write(ref *(long*)sys, 2);
                        }
                    });
                    runs.Add((v, vcpu, host));
                    vcpu.Start();
                    host.Start();
                }
                go.Set();
                foreach (var r in runs) { r.Host.Join(); r.Vcpu.Join(); }
                foreach (var r in runs) if ((r.Vcpu.Error ?? r.Host.Error) is { } error) throw error;
                return [.. runs.Select(r => GuestNs(r.Processor) / n)];
            }
        }

        /// <summary>How soon WHvCancelRunVirtualProcessor stops a running processor, and how soon it runs again.</summary>
        private void CancelLatency()
        {
            int n = quick ? 50 : 300;
            ulong* spinning = _v.Mailbox + Mb.Spinning;
            *spinning = 0;
            var stops = new double[n];
            var restarts = new double[n];
            long returned = 0, cancels = 0, reran = 0;
            bool quit = false;
            _v.Start(Guest.t_cancel_spin);
            _v.Deadline(0);
            var vcpu = StartVcpu(() =>
            {
                while (true)
                {
                    Volatile.Write(ref reran, Stopwatch.GetTimestamp());
                    var e = _v.Run();
                    long now = Stopwatch.GetTimestamp();
                    if (e.Reason != ExitCanceled) throw new GuestException($"exit {Machine.Describe(e)}");
                    Volatile.Write(ref returned, now);
                    Interlocked.Increment(ref cancels);
                    if (Volatile.Read(ref quit)) return;
                }
            });
            try
            {
                for (int i = 0; i < n; i++)
                {
                    // Running: the count moves
                    ulong seen = Volatile.Read(ref *spinning);
                    long w0 = Stopwatch.GetTimestamp();
                    while (Volatile.Read(ref *spinning) == seen)
                    {
                        if (!vcpu.IsAlive) throw vcpu.Error ?? new InvalidOperationException("the processor's thread ended");
                        if (Stopwatch.GetTimestamp() - w0 > 5 * Stopwatch.Frequency) throw new TimeoutException("the guest does not run");
                    }
                    long moved = Stopwatch.GetTimestamp();
                    if (i > 0) restarts[i] = Ns(moved - Volatile.Read(ref reran));
                    while (Stopwatch.GetTimestamp() - moved < Stopwatch.Frequency / 5000) { }   // 200 µs of running
                    long t0 = Stopwatch.GetTimestamp();
                    Cancel();
                    while (Interlocked.Read(ref cancels) == i)
                    {
                        if (!vcpu.IsAlive) throw vcpu.Error ?? new InvalidOperationException("the processor's thread ended");
                        if (Stopwatch.GetTimestamp() - t0 > 5 * Stopwatch.Frequency) throw new TimeoutException("the cancel did not stop the processor");
                    }
                    stops[i] = Ns(Volatile.Read(ref returned) - t0);
                }
            }
            finally
            {
                Volatile.Write(ref quit, true);
                while (vcpu.IsAlive)
                {
                    Cancel();
                    Thread.Sleep(10);
                }
                vcpu.Join();
                _v.Settle();
            }
            if (vcpu.Error is not null) throw vcpu.Error;
            Array.Sort(stops);
            var r = restarts.Skip(1).Order().ToArray();
            Report("WHvCancelRunVirtualProcessor until WHvRunVirtualProcessor returns", Pct(stops, 0.5), $"{n} times: 10% {Ns(Pct(stops, 0.1))}, 90% {Ns(Pct(stops, 0.9))}, max {Ns(stops[^1])}");
            Report("WHvRunVirtualProcessor again until the guest runs", Pct(r, 0.5), $"10% {Ns(Pct(r, 0.1))}, 90% {Ns(Pct(r, 0.9))}, max {Ns(r[^1])}");

            void Cancel() => _v.Cancel();
        }

        /// <summary>
        /// WHvRequestInterrupt to a processor that runs EL0: how long the call takes, and how soon the shim's handler
        /// has run. An SGI, whose processor DestinationAddress should name, and an SPI that the guest has routed to
        /// itself, on each of the two processors; and the SPI to a processor that sleeps in WFI.
        /// </summary>
        private void Kicks()
        {
            if (!_m.GicConfigured) { Console.WriteLine("  (the partition has no GICv3)"); return; }
            int n = quick ? 50 : 1000;
            foreach (var v in new[] { _m.First, _m.Second! })
            {
                foreach (var (name, intid, destination, asleep) in new[] { ("SGI 1", 1u, (ulong)v.Index, false), ("SPI 32", 32u, 0UL, false), ("SPI 32", 32u, 0UL, true) })
                {
                    string what = $"WHvRequestInterrupt, {name} to processor {v.Index}{(asleep ? " in WFI" : "")}";
                    _doing = what;
                    ulong* kicks = v.Mailbox + Mb.Kicks;
                    v.Mailbox[Mb.State] = 0;
                    v.Mailbox[Mb.KickQuit] = 0;
                    v.Mailbox[Mb.IrqOther] = 0;
                    v.Start(asleep ? Guest.t_wfi : Guest.t_kick, 1UL << 60);
                    var vcpu = new VcpuThread(() => { Pin(pin[0]); v.RunToDone(seconds: 60); });
                    vcpu.Start();
                    Pin(pin[1]);
                    var calls = new double[n];
                    var arrivals = new double[n];
                    int got = 0;
                    string? refused = null;
                    string busy = "";
                    try
                    {
                        Await(v.Mailbox + Mb.State, 1, vcpu);
                        if (asleep)
                        {
                            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
                            Thread.Sleep(500);
                            busy = $"; asleep for 500 ms, the process used {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds:F0} ms of CPU";
                        }
                        for (; got < n; got++)
                        {
                            ulong before = Volatile.Read(ref *kicks);
                            long t = Stopwatch.GetTimestamp();
                            if (asleep) Thread.Sleep(1);
                            else while (Stopwatch.GetTimestamp() - t < Stopwatch.Frequency / 10_000) { }     // 100 µs of running
                            t = Stopwatch.GetTimestamp();
                            int hr = Request(intid, destination, true);
                            long called = Stopwatch.GetTimestamp();
                            if (hr < 0) { refused = $"refused: 0x{hr:x8}"; break; }
                            while (Volatile.Read(ref *kicks) == before && Stopwatch.GetTimestamp() - t < Stopwatch.Frequency) { }
                            long arrived = Stopwatch.GetTimestamp();
                            if (Volatile.Read(ref *kicks) == before) { refused = "accepted, but no interrupt came in 1 s"; break; }
                            calls[got] = Ns(called - t);
                            arrivals[got] = Ns(arrived - t);
                            if (intid >= 32) Request(intid, destination, false);
                        }
                    }
                    finally
                    {
                        // Out of EL0 by an interrupt that comes, or by a cancel
                        Volatile.Write(ref v.Mailbox[Mb.KickQuit], 1);
                        if (refused is null) Request(intid, destination, true);
                        long t = Stopwatch.GetTimestamp();
                        while (refused is null && vcpu.IsAlive && Stopwatch.GetTimestamp() - t < Stopwatch.Frequency) Thread.Sleep(1);
                        if (vcpu.IsAlive) v.Deadline(0.001);
                        vcpu.Join();
                        if (refused is null && intid >= 32) Request(intid, destination, false);
                        if (vcpu.Error is not null) v.Settle();
                        Unpin();
                    }
                    if (refused is not null)
                    {
                        Console.WriteLine($"  {what}: {refused}");
                        _results.Add((what, "-", refused));
                        continue;
                    }
                    Array.Sort(calls);
                    Array.Sort(arrivals);
                    Report($"{what}: until its handler has run", Pct(arrivals, 0.5), $"{n} times: 10% {Ns(Pct(arrivals, 0.1))}, 90% {Ns(Pct(arrivals, 0.9))}, max {Ns(arrivals[^1])}; the call alone {Ns(Pct(calls, 0.5))}; INTID {v.Mailbox[Mb.IrqOther] & 0xFFFFFF}{busy}");
                }
            }

            int Request(uint intid, ulong destination, bool asserted)
            {
                var i = new InterruptControl { Control = asserted ? InterruptAsserted : 0, DestinationAddress = destination, RequestedVector = intid };
                return WHvRequestInterrupt(_m.Partition, &i, (uint)sizeof(InterruptControl));
            }
        }

        /// <summary>
        /// The virtual timer's interrupt through the partition's GICv3, taken by the EL1 shim from EL0: how late it
        /// comes, and what EL0 loses to it. EL0 counts down the same number in every run, without interrupts and with
        /// them by turns, so each run with them is measured against its two neighbours without.
        /// </summary>
        private void TimerInterrupts()
        {
            if (!_m.GicConfigured)
            {
                Console.WriteLine("  (the partition has no GICv3)");
                _results.Add(("timer", "skipped", "no GICv3"));
                return;
            }
            Pin(pin[0]);
            try
            {
                ulong bound = 300_000_000UL / (ulong)_scale;
                int pairs = quick ? 3 : 15;
                foreach (double interval in new[] { 1000.0, 100.0 })
                {
                    var plain = new List<double> { RunTimer(_freq * 100, bound) };
                    if (_v.Mailbox[Mb.IrqCount] != 0) throw new InvalidOperationException("an interrupt came before its deadline");
                    var lost = new List<double>();
                    var late = new List<double>();
                    for (int i = 0; i < pairs; i++)
                    {
                        double took = RunTimer((ulong)(_freq * interval / 1e6), bound);
                        int got = (int)_v.Mailbox[Mb.IrqCount];
                        ulong* log = (ulong*)(_m.Ram + Machine.BufferOff);
                        for (int j = 0; j < got; j++) late.Add(log[j] * 1e9 / _freq);
                        plain.Add(RunTimer(_freq * 100, bound));
                        if (got > 0) lost.Add((took - (plain[^2] + plain[^1]) / 2) / got);
                    }
                    string other = _v.Mailbox[Mb.IrqOther] != 0 ? $", another interrupt: INTID {_v.Mailbox[Mb.IrqOther] & 0xFFFFFF}" : "";
                    if (late.Count == 0)
                    {
                        Report($"virtual timer every {interval} µs", double.NaN, $"no interrupt in {Ns(plain[0])}{other}");
                        continue;
                    }
                    double[] l = [.. late.Order()], e = [.. lost.Order()];
                    Report($"virtual timer every {interval} µs: deadline to handler", Pct(l, 0.5), $"{l.Length} interrupts: 10% {Ns(Pct(l, 0.1))}, 90% {Ns(Pct(l, 0.9))}, 99% {Ns(Pct(l, 0.99))}, max {Ns(l[^1])}{other}");
                    Report($"virtual timer every {interval} µs: what EL0 loses to one", Pct(e, 0.5), $"{e.Length} runs of {Ms(Median(plain))} between two without interrupts: {Ns(e[0])} to {Ns(e[^1])}");
                }
            }
            finally
            {
                _v.Mailbox[Mb.IrqLog] = 0;
                Unpin();
            }
        }

        private double RunTimer(ulong interval, ulong bound)
        {
            _v.Mailbox[Mb.IrqInterval] = interval;
            _v.Mailbox[Mb.IrqLimit] = Machine.BufferSize / 8;
            _v.Mailbox[Mb.IrqLog] = Machine.RamGpa + Machine.BufferOff;
            _v.Start(Guest.t_timer, bound);
            return TimeToDone(e =>
            {
                if (e.IsMemory && e.Gpa >= Machine.GicdGpa && e.Gpa < Machine.GicrGpa + 2 * Machine.GicrSize)
                    throw new GuestException($"the GIC is not emulated: {Machine.Describe(e)}");
                return false;
            }, seconds: 20).Guest;
        }

        /// <summary>
        /// One broadcast TLB invalidation with its DSB, by what the partition's other processor does meanwhile: whether
        /// it ends at all, and when. A machine of its own for each, since a processor that waits forever is lost.
        /// </summary>
        private void Broadcasts()
        {
            _m.Dispose();
            foreach (var (op, what) in new[] { (1UL, "TLBI VAE1IS, DSB ISH"), (3UL, "TLBI VMALLE1IS, DSB ISH"), (4UL, "IC IVAU, DSB ISH") })
                foreach (string other in new[] { "there is none", "never run", "computing at EL0", "in WFI", "stopped by an exit", "stopped by a cancel", "stopped by an exit, run again after 200 ms" })
                {
                    _doing = $"{what}, the other processor: {other}";
                    using var m = new Machine(other == "there is none" ? 1u : 2u);
                    m.First.Start(Guest.t_info);
                    m.First.RunToDone(seconds: 2);
                    ulong alu = Machine.RamGpa + Guest.c_alu;
                    VcpuThread? second = null;
                    if (other.StartsWith("stopped by an exit"))
                    {
                        m.Second!.Start(Guest.t_compute, 1_000_000, 0, 0, alu);
                        m.Second.RunToDone(seconds: 2);
                    }
                    if (other == "stopped by a cancel")
                    {
                        m.Second!.Start(Guest.t_cancel_spin);
                        second = new VcpuThread(() => { while (m.Second.Run().Reason != ExitCanceled) { } });
                        second.Start();
                        Await(m.Second.Mailbox + Mb.Spinning, second);
                        m.Second.Cancel();
                        second.Join();
                        second = null;
                    }
                    if (other == "in WFI")
                    {
                        m.Second!.Start(Guest.t_wfi);
                        second = new VcpuThread(() => { try { m.Second.RunToDone(seconds: 4); } catch (TimeoutException) { } });
                        second.Start();
                        Await(m.Second.Mailbox + Mb.State, 1, second);
                    }
                    if (other == "computing at EL0") StartSecond();
                    Thread.Sleep(20);
                    m.First.Start(Guest.t_tlbi, 1, op, Machine.RamGpa + Machine.FaultOff);
                    long t0 = Stopwatch.GetTimestamp(), ended = 0;
                    var first = new VcpuThread(() => { m.First.RunToDone(seconds: 2); Volatile.Write(ref ended, Stopwatch.GetTimestamp()); });
                    first.Start();
                    if (other.EndsWith("run again after 200 ms")) { Thread.Sleep(200); StartSecond(); }
                    first.Join();
                    second?.Join();
                    string result = first.Error is null ? $"ended after {Ns(Ns(ended - t0))}, by the guest's clock {Ns(GuestNs(m.First))}" : $"never ended: {first.Error.Message}";
                    Console.WriteLine($"  {_doing}: {result}");
                    _results.Add(($"one {what}; the other processor: {other}", first.Error is null ? Ns(GuestNs(m.First)) : "never ends", result));

                    void StartSecond()
                    {
                        m.Second!.Start(Guest.t_compute, 300_000_000, 0, 0, alu);
                        second = new VcpuThread(() => { Pin(pin[2]); m.Second.RunToDone(seconds: 5); });
                        second.Start();
                    }
                }
            _m = new Machine();
            _v = _m.First;
        }

        /// <summary>
        /// TLB invalidations, on the processor itself and broadcast, before the other processor has run and while it
        /// computes (a broadcast waits for a processor that has run and stopped: <see cref="Broadcasts"/>); what a broadcast costs the other one; and a page taken away from a processor that reads it all
        /// the time, which shows that the broadcast reaches it.
        /// </summary>
        private void TlbInvalidations()
        {
            ulong page = Machine.RamGpa + Machine.FaultOff;
            string[] ops = ["TLBI VAE1, DSB NSH, ISB", "TLBI VAE1IS, DSB ISH, ISB", "TLBI VMALLE1, DSB NSH, ISB", "TLBI VMALLE1IS, DSB ISH, ISB", "IC IVAU, DSB ISH, ISB"];
            ulong rounds = 400_000_000UL / (ulong)_scale;
            ulong alu = Machine.RamGpa + Guest.c_alu;
            var counts = new ulong[ops.Length];
            var alone = new double[ops.Length];
            _m.Dispose();
            _m = new Machine();
            _v = _m.First;
            _v.Start(Guest.t_info);
            _v.RunToDone();
            Pin(pin[0]);
            try
            {
                for (int op = 0; op < ops.Length; op++)
                {
                    // So many that they take 20 ms: what one costs is not known before, and may be a lot
                    ulong n = 1;
                    double took1 = 0;
                    while (n < 200_000)
                    {
                        _doing = $"{ops[op]}, {n} times, the other processor never run";
                        took1 = Invalidate(op, n);
                        if (took1 > 1e6) break;
                        n *= 4;
                    }
                    n = Math.Clamp((ulong)(20e6 / (took1 / n)), 1, 200_000) / (ulong)_scale + 1;
                    counts[op] = n;
                    alone[op] = double.MaxValue;
                    for (int i = 0; i < 5; i++) alone[op] = Math.Min(alone[op], Invalidate(op, n) / n);
                }
                for (int op = 0; op < ops.Length; op++)
                {
                    ulong n = counts[op];
                    _doing = $"{ops[op]}, {n} times, the other processor computing";
                    var beside = new List<double>();
                    var cost = new List<double>();
                    double quiet = Victim(null);
                    for (int i = 0; i < 3; i++)
                    {
                        double took = 0;
                        double hit = Victim(() => took = Invalidate(op, n));
                        double quietAfter = Victim(null);
                        beside.Add(took / n);
                        cost.Add((hit - (quiet + quietAfter) / 2) / n);
                        quiet = quietAfter;
                    }
                    Report(ops[op], alone[op], $"{n} times, the other processor never run; while it computes {Ns(Median(beside))}, which costs that one {Ns(Median(cost))} each");
                }

                // The second processor reads the page; the first takes it away, again and again
                _doing = "a page taken from a processor that reads it";
                var second = _m.Second!;
                ulong times = 100_000UL / (ulong)_scale;
                ulong* word = (ulong*)(_m.Ram + Machine.FaultOff);
                *word = 0;
                second.Mailbox[Mb.State] = 0;
                second.Start(Guest.t_hammer, page);
                var reader = new VcpuThread(() => { Pin(pin[2]); second.RunToDone(seconds: 60); });
                reader.Start();
                double shot;
                try
                {
                    Await(second.Mailbox + Mb.State, 1, reader);
                    _v.Start(Guest.t_shootdown, times, Machine.RamGpa + Machine.MailboxOff + 0x1000 + Mb.FCount * 8, _m.LeafVa(page), page);
                    shot = TimeToDone(null, seconds: 20).Guest / times;
                }
                finally
                {
                    Volatile.Write(ref *word, 1);
                    reader.Join();
                    *word = 0;
                }
                if (reader.Error is not null) throw reader.Error;
                Report("a page taken from a processor that reads it: until it has faulted and mapped the page again", shot, $"{times} times, {second.Mailbox[Mb.FCount]} faults");
            }
            finally
            {
                Unpin();
            }

            double Invalidate(int op, ulong times)
            {
                _v.Start(Guest.t_tlbi, times, (ulong)op, page);
                return TimeToDone(null, seconds: 5).Guest;
            }

            // What a fixed computation takes on the second processor, by itself or with something beside it
            double Victim(Action? beside)
            {
                var second = _m.Second!;
                second.Start(Guest.t_compute, rounds, 0, 0, alu);
                var t = new VcpuThread(() => { Pin(pin[2]); second.RunToDone(seconds: 60); });
                t.Start();
                try
                {
                    if (beside is not null)
                    {
                        Thread.Sleep(5);
                        beside();
                        if (!t.IsAlive) throw new InvalidOperationException("the computation ended first");
                    }
                }
                finally
                {
                    t.Join();
                }
                if (t.Error is not null) throw t.Error;
                return GuestNs(second);
            }
        }

        /// <summary>
        /// The same functions in this process and at EL0 in the virtual machine, by turns on one logical processor
        /// after another; and what is taken from either while it runs.
        /// </summary>
        private void Compute()
        {
            byte* code = (byte*)VirtualAlloc(null, 0x1_0000, MemCommit | MemReserve, PageExecuteReadWrite);
            if (code == null) throw new OutOfMemoryException("VirtualAlloc (code)");
            try
            {
                Guest.Code.CopyTo(new Span<byte>(code, 0x1_0000));
                FlushInstructionCache(GetCurrentProcess(), code, 0x1_0000);
                byte* buffer = _m.Ram + Machine.BufferOff;
                ulong x = 88172645463325252UL;
                for (ulong i = 0; i < Machine.BufferSize / 8; i++)
                {
                    x ^= x << 13; x ^= x >> 7; x ^= x << 17;
                    ((ulong*)buffer)[i] = x;
                }
                if (_m.Large != null) Buffer.MemoryCopy(buffer, _m.Large, Machine.BufferSize, Machine.BufferSize);
                ulong guestBuffer = Machine.RamGpa + Machine.BufferOff, size = Machine.BufferSize, scale = (ulong)_scale;
                ulong chases = 10_000_000UL / scale;
                List<(string Name, int Fn, ulong Guest, ulong Host, ulong A1, ulong A2)> cases =
                [
                    ("dependent multiply (no memory)", Guest.c_alu, 200_000_000UL / scale, 200_000_000UL / scale, 0, 0),
                    ("random reads in 1 MiB", Guest.c_chase, guestBuffer, (ulong)buffer, 1 << 20, 20_000_000UL / scale),
                    ("random reads in 64 MiB", Guest.c_chase, guestBuffer, (ulong)buffer, size, chases),
                    ("random reads in 64 MiB, 2 MiB blocks in stage 1", Guest.c_chase, Machine.BlockVa, (ulong)buffer, size, chases),
                    ("sequential reads of 64 MiB", Guest.c_seq, guestBuffer, (ulong)buffer, size, 32UL / scale),
                ];
                if (_m.Large != null)
                {
                    cases.Add(("random reads in 64 MiB of large pages", Guest.c_chase, Machine.LargeGpa, (ulong)_m.Large, size, chases));
                    cases.Add(("random reads in 64 MiB of large pages, 2 MiB blocks in stage 1", Guest.c_chase, Machine.LargeBlockVa, (ulong)_m.Large, size, chases));
                }
                int rounds = quick ? 3 : 7;
                foreach (int processor in on)
                {
                    Pin(processor);
                    foreach (var c in cases)
                    {
                        nint f = (nint)(code + c.Fn);
                        ulong nativeResult = 0, vmResult = 0;
                        var native = new List<double>();
                        var vm = new List<double>();
                        for (int i = 0; i < rounds; i++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            nativeResult = Call(f, c.Host, c.A1, c.A2);
                            native.Add(Ns(Stopwatch.GetTimestamp() - t0));
                            vm.Add(InMachine(c.Fn, c.Guest, c.A1, c.A2));
                            vmResult = _v.Mailbox[Mb.R0];
                        }
                        string same = vmResult == nativeResult ? "same result" : $"DIFFERENT RESULTS 0x{nativeResult:x} 0x{vmResult:x}";
                        string detail = $"medians of {rounds} by turns: in the VM {Ms(Median(vm))} (best {Ms(vm.Min())}), in this process {Ms(Median(native))} (best {Ms(native.Min())}); {same}";
                        Console.WriteLine($"  processor {processor}, {c.Name}: {Median(vm) / Median(native):F3}x; {detail}");
                        _results.Add(($"compute on {processor}: {c.Name}", $"{Median(vm) / Median(native):F3}x", detail));
                    }
                    // What neither gets: gaps of more than a microsecond in a loop that reads the counter
                    ulong ticks = _freq / scale, threshold = _freq / 1_000_000;
                    ulong hostGaps = Call((nint)(code + Guest.c_gaps), ticks, threshold, 0);
                    InMachine(Guest.c_gaps, ticks, threshold, 0);
                    string gaps = $"in the VM {Gaps(_v.Mailbox[Mb.R0])}, in this process {Gaps(hostGaps)}";
                    Console.WriteLine($"  processor {processor}, taken away: {gaps}");
                    _results.Add(($"compute on {processor}: time taken away", "", gaps));
                    Unpin();

                    string Gaps(ulong g) => $"{(g & 0xFF_FFFF_FFFF) * 100.0 / ticks:F2}% in {(g >> 40) * _freq / ticks} gaps a second";
                }
            }
            finally
            {
                Unpin();
                VirtualFree(code, 0, MemRelease);
            }

            static ulong Call(nint f, ulong a0, ulong a1, ulong a2) => ((delegate* unmanaged<ulong, ulong, ulong, ulong>)f)(a0, a1, a2);

            double InMachine(int fn, ulong a0, ulong a1, ulong a2)
            {
                _v.Start(Guest.t_compute, a0, a1, a2, Machine.RamGpa + (ulong)fn);
                return TimeToDone(null, seconds: 120).Guest;
            }
        }

        // -------------------------------------------------------------------------------------------------------
        // Helpers

        /// <summary>Runs to done and returns the time by the host's clock and by the guest's (MB_T0 to MB_T1), in ns.</summary>
        private (double Host, double Guest) TimeToDone(Func<Vcpu.Exit, bool>? onExit, double seconds = 30)
        {
            long t0 = Stopwatch.GetTimestamp();
            _v.RunToDone(onExit, seconds);
            return (Ns(Stopwatch.GetTimestamp() - t0), GuestNs());
        }

        private double GuestNs() => GuestNs(_v);

        private double GuestNs(Vcpu v) => (double)(v.Mailbox[Mb.T1] - v.Mailbox[Mb.T0]) * 1e9 / _freq;

        private static double Median(List<double> values) => Pct([.. values.Order()], 0.5);

        private static (double Host, double Guest) Best(int rounds, Func<(double Host, double Guest)> run)
        {
            var best = (Host: double.MaxValue, Guest: double.MaxValue);
            for (int i = 0; i < rounds; i++)
            {
                var r = run();
                if (r.Guest < best.Guest) best = r;
            }
            return best;
        }

        private static double BestHost(int rounds, Action run)
        {
            double best = double.MaxValue;
            for (int i = 0; i < rounds; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                run();
                best = Math.Min(best, Ns(Stopwatch.GetTimestamp() - t0));
            }
            return best;
        }

        private static double Ns(long ticks) => ticks * 1e9 / Stopwatch.Frequency;

        private static string Ns(double ns) => double.IsNaN(ns) ? "-" : ns >= 10_000 ? $"{ns / 1000:F1} µs" : ns >= 100 ? $"{ns:F0} ns" : $"{ns:F1} ns";

        private static string Ms(double ns) => $"{ns / 1e6:F1} ms";

        private static double Pct(double[] sorted, double p) => sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * p))];

        private void Report(string name, double ns, string detail)
        {
            Console.WriteLine($"  {name}: {Ns(ns)}{(detail.Length > 0 ? $" ({detail})" : "")}");
            _results.Add((name, Ns(ns), detail));
        }

        private void Exchange(ulong* word, long send, long expect, VcpuThread vcpu)
        {
            Volatile.Write(ref *(long*)word, send);
            Await(word, expect, vcpu);
        }

        private static void Await(ulong* word, long expect, VcpuThread vcpu)
        {
            int spins = 0;
            long t0 = 0;
            while (Volatile.Read(ref *(long*)word) != expect)
            {
                if (++spins < 1 << 16) continue;
                spins = 0;
                if (!vcpu.IsAlive) throw vcpu.Error ?? new InvalidOperationException("the processor stopped");
                if (t0 == 0) t0 = Stopwatch.GetTimestamp();
                else if (Stopwatch.GetTimestamp() - t0 > 5 * Stopwatch.Frequency) throw new TimeoutException("no answer from the guest");
            }
        }

        private static void Await(ulong* word, VcpuThread vcpu)
        {
            while (Volatile.Read(ref *word) == 0)
                if (!vcpu.IsAlive) throw vcpu.Error ?? new InvalidOperationException("the processor stopped");
        }

        private VcpuThread StartVcpu(Action run)
        {
            var t = new VcpuThread(() =>
            {
                Pin(pin[0]);
                run();
            });
            t.Start();
            return t;
        }

        [ThreadStatic] private static nuint _savedAffinity;

        private static void Pin(int processor)
        {
            if (processor < 0) return;
            nuint before = SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << processor);
            if (_savedAffinity == 0) _savedAffinity = before;
        }

        private static void Unpin()
        {
            if (_savedAffinity == 0) return;
            SetThreadAffinityMask(GetCurrentThread(), _savedAffinity);
            _savedAffinity = 0;
        }
    }

    /// <summary>A thread that runs a virtual processor, or talks to one, and keeps what it threw.</summary>
    internal sealed class VcpuThread
    {
        private readonly Thread _thread;
        public Exception? Error { get; private set; }

        public VcpuThread(Action run) => _thread = new Thread(() =>
        {
            try { run(); }
            catch (Exception ex) { Error = ex; }
        }) { IsBackground = true, Name = "virtual processor" };

        public bool IsAlive => _thread.IsAlive;
        public void Start() => _thread.Start();
        public void Join() => _thread.Join();
    }
}
