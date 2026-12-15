// What the Windows Hypervisor Platform costs on an arm64 host, for running a guest's AArch64 code in a virtual
// machine instead of translating it (README.md; docs/guest-cpu-engine.md, "Or nothing translated").
//
//   whp-arm64 [--quick] [--only NAME,...] [--pin VCPU,HOST]
//
// NAME: info probe hvc mmio regs s2 svc fault spin syscall cancel timer compute
// --pin: the logical processors of the virtual processor's thread and of the host's, for spin and syscall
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
int pinVcpu = -1, pinHost = -1;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--quick": quick = true; break;
        case "--only": only.UnionWith(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries)); break;
        case "--pin":
            var pins = args[++i].Split(',');
            pinVcpu = int.Parse(pins[0]);
            pinHost = int.Parse(pins[1]);
            break;
        default:
            Console.Error.WriteLine($"unknown option {args[i]}");
            return 2;
    }
}

var bench = new Bench(quick, pinVcpu, pinHost);
return bench.Main(only);

namespace WhpArm64
{
    internal sealed unsafe class Bench(bool quick, int pinVcpu, int pinHost)
    {
        private Machine _m = null!;
        private ulong _freq;          // CNTFRQ_EL0
        private readonly List<(string Name, string Value, string Detail)> _results = [];
        private readonly List<(string Name, ulong Fid, int Entry, int Insn, bool Step)> _exitingCalls = [];
        private bool _psciByHvc;
        private readonly int _scale = quick ? 10 : 1;

        public int Main(HashSet<string> only)
        {
            Environment();
            if (!Capabilities()) return 1;
            try
            {
                _m = new Machine();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"The partition could not be made: {ex.Message}");
                return 1;
            }
            foreach (var n in _m.Notes) Console.WriteLine($"  note: {n}");
            Console.WriteLine();

            (string Name, Action Run)[] tests =
            [
                ("info", Info),
                ("probe", Probes),
                ("hvc", HvcLoops),
                ("mmio", MmioExits),
                ("regs", Registers),
                ("s2", Stage2Faults),
                ("svc", NullSyscalls),
                ("fault", GuestFaults),
                ("spin", SpinRoundTrips),
                ("syscall", SyscallsToHost),
                ("cancel", CancelLatency),
                ("timer", TimerInterrupts),
                ("compute", Compute),
            ];
            if (only.Contains("hvc")) only.Add("probe");
            int failed = 0;
            foreach (var (name, run) in tests)
            {
                if (only.Count > 0 && !only.Contains(name) && name != "info") continue;
                Console.WriteLine($"== {name}");
                try
                {
                    run();
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"  FAILED: {ex.GetType().Name}: {ex.Message}");
                    _results.Add((name, "failed", ex.Message));
                    if (name == "info") break;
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
            _m.Start(Guest.t_info);
            _m.RunToDone(seconds: 10);
            ulong* r = _m.Mailbox + Mb.R0;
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
            _m.Mailbox[Mb.Skip] = 1;
            try
            {
                foreach (var (name, entry, insn, fid) in probes)
                {
                    _m.Mailbox[Mb.ProbeEsr] = 0;
                    _m.Mailbox[Mb.R0] = 0xDEAD;
                    ulong insnVa = Machine.RamGpa + (ulong)insn;
                    string? exited = null, failed = null;
                    bool step = false;
                    _m.Start(entry, 1, fid);
                    try
                    {
                        _m.RunToDone(e =>
                        {
                            if (e.Reason != ExitHypercall) return false;
                            ulong pc = _m.Get(Pc);
                            exited = $"exit to this process: immediate {e.Immediate}, X0 0x{e.X0:x}; the exit's PC {Rel(e.Pc, insnVa)}, the register {Rel(pc, insnVa)}";
                            step = pc == insnVa;
                            if (step) _m.Set((Pc, insnVa + 4), (X0, 0x5A5A));
                            else _m.Set((X0, 0x5A5A));
                            return true;
                        }, seconds: 5);
                    }
                    catch (Exception ex)
                    {
                        failed = ex.Message;
                    }
                    ulong esr = _m.Mailbox[Mb.ProbeEsr];
                    ulong x0 = _m.Mailbox[Mb.R0];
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
                _m.Mailbox[Mb.Skip] = 0;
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
                    _m.Start(Guest.t_hvc0_loop, (ulong)n, 0x8400_0000);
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
                    _m.Start(entry, (ulong)n, fid);
                    return TimeToDone(e =>
                    {
                        if (e.Reason != ExitHypercall) return false;
                        if (step) _m.SetPc(insnVa + 4);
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
                _m.Start(Guest.t_mmio_loop, (ulong)n);
                return TimeToDone(e =>
                {
                    if (!e.IsMemory || e.Gpa != Machine.ExitGpa) return false;
                    pcNote ??= $"the exit's PC {(e.Pc == insnVa ? "at the store" : $"0x{e.Pc:x}, not at the store")}, syndrome 0x{e.Syndrome:x}";
                    _m.SetPc(insnVa + 4);
                    return true;
                });
            });
            Report("write to an unmapped page: exit to this process and back", guest / n, $"{n} writes, the PC stepped by this process ({pcNote}); host's clock {Ns(host / n)}");
        }

        /// <summary>What reading and writing the virtual processor's registers costs, as an exit handler does.</summary>
        private void Registers()
        {
            _m.Start(Guest.done);
            _m.RunToDone();
            long n = 20_000 / _scale;
            ulong pc = _m.Get(Pc);
            double set = BestHost(3, () => { for (long i = 0; i < n; i++) _m.SetPc(pc); }) / n;
            double get = BestHost(3, () => { for (long i = 0; i < n; i++) _m.Get(Pc); }) / n;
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
                _m.Start(Guest.t_s2_touch, Machine.S2Gpa, pages);
                long t0 = Stopwatch.GetTimestamp();
                _m.RunToDone(e =>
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

        /// <summary>SVC from EL0 to the EL1 shim and ERET back, all in the virtual machine.</summary>
        private void NullSyscalls()
        {
            long n = 5_000_000 / _scale;
            var (host, guest) = Best(3, () =>
            {
                _m.Start(Guest.t_svc_loop, (ulong)n);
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
                _m.Start(Guest.t_fault_loop, pages, 1);
                _m.RunToDone();
                if (_m.Mailbox[Mb.FCount] != pages) throw new InvalidOperationException($"{_m.Mailbox[Mb.FCount]} faults for {pages} pages");
                faulting = Math.Min(faulting, GuestNs() / pages);
                _m.Start(Guest.t_fault_loop, pages, 0);
                _m.RunToDone();
                if (_m.Mailbox[Mb.FCount] != 0) throw new InvalidOperationException($"{_m.Mailbox[Mb.FCount]} faults on mapped pages");
                mapped = Math.Min(mapped, GuestNs() / pages);
            }
            Report("data abort from EL0 mapped by EL1, in the VM", faulting - mapped, $"{pages} pages a round, best of {rounds}; the read alone {Ns(mapped)}");
        }

        /// <summary>A word through the mailbox to EL1 spinning in the VM and its answer back: no exits.</summary>
        private void SpinRoundTrips()
        {
            long n = 200_000 / _scale;
            ulong* state = _m.Mailbox + Mb.State;
            var results = new List<double>();
            for (int round = 0; round < 3; round++)
            {
                *state = 0;
                _m.Start(Guest.t_spin_loop);
                var vcpu = StartVcpu(() => _m.RunToDone(seconds: 60));
                Pin(pinHost);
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

        /// <summary>SVC from EL0, passed by the EL1 shim through the mailbox to a host thread and answered: no exits.</summary>
        private void SyscallsToHost()
        {
            long n = 200_000 / _scale;
            ulong* sys = _m.Mailbox + Mb.Sys;
            var host = new List<double>();
            var guest = new List<double>();
            for (int round = 0; round < 3; round++)
            {
                *sys = 0;
                _m.Start(Guest.t_svc_host, (ulong)n);
                var vcpu = StartVcpu(() => _m.RunToDone(seconds: 60));
                Pin(pinHost);
                try
                {
                    long t0 = Stopwatch.GetTimestamp();
                    for (long i = 0; i < n; i++)
                    {
                        Await(sys, 1, vcpu);
                        Volatile.Write(ref *(long*)sys, 2);
                    }
                    vcpu.Join();
                    host.Add(Ns(Stopwatch.GetTimestamp() - t0) / n);
                }
                finally
                {
                    vcpu.Join();
                    Unpin();
                }
                if (vcpu.Error is not null) throw vcpu.Error;
                guest.Add(GuestNs() / n);
            }
            Report("SVC from EL0 answered by a host thread through the mailbox", guest.Min(), $"{n} calls, best of 3; host's clock {Ns(host.Min())}");
        }

        /// <summary>How soon WHvCancelRunVirtualProcessor stops a running processor, and how soon it runs again.</summary>
        private void CancelLatency()
        {
            int n = quick ? 50 : 300;
            ulong* spinning = _m.Mailbox + Mb.Spinning;
            *spinning = 0;
            var stops = new double[n];
            var restarts = new double[n];
            long returned = 0, cancels = 0, reran = 0;
            bool quit = false;
            _m.Start(Guest.t_cancel_spin);
            _m.Deadline(0);
            var vcpu = StartVcpu(() =>
            {
                while (true)
                {
                    Volatile.Write(ref reran, Stopwatch.GetTimestamp());
                    var e = _m.Run();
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
                _m.Settle();
            }
            if (vcpu.Error is not null) throw vcpu.Error;
            Array.Sort(stops);
            var r = restarts.Skip(1).Order().ToArray();
            Report("WHvCancelRunVirtualProcessor until WHvRunVirtualProcessor returns", Pct(stops, 0.5), $"{n} times: 10% {Ns(Pct(stops, 0.1))}, 90% {Ns(Pct(stops, 0.9))}, max {Ns(stops[^1])}");
            Report("WHvRunVirtualProcessor again until the guest runs", Pct(r, 0.5), $"10% {Ns(Pct(r, 0.1))}, 90% {Ns(Pct(r, 0.9))}, max {Ns(r[^1])}");

            void Cancel() => _m.Cancel();
        }

        /// <summary>The virtual timer's interrupt through the partition's GICv3, taken by the EL1 shim from EL0.</summary>
        private void TimerInterrupts()
        {
            if (!_m.GicConfigured)
            {
                Console.WriteLine("  (the partition has no GICv3)");
                _results.Add(("timer", "skipped", "no GICv3"));
                return;
            }
            // How fast EL0 counts down without interrupts: one long period
            ulong bound = 600_000_000UL / (ulong)_scale;
            var (_, plain) = RunTimer(_freq * 100, 1, bound);
            ulong leftPlain = _m.Mailbox[Mb.R0];
            if (_m.Mailbox[Mb.IrqCount] != 0) throw new InvalidOperationException("an interrupt came before its deadline");
            double perIteration = plain / (bound - leftPlain);
            foreach (var (interval, count) in new[] { (1000.0, 200), (100.0, 1000) })
            {
                ulong ticks = (ulong)(_freq * interval / 1e6);
                ulong limit = (ulong)(count / _scale);
                var (_, took) = RunTimer(ticks, limit, 4_000_000_000UL);
                ulong got = _m.Mailbox[Mb.IrqCount];
                ulong left = _m.Mailbox[Mb.R0];
                double counted = (4_000_000_000UL - left) * perIteration;
                string other = _m.Mailbox[Mb.IrqOther] != 0 ? $", another interrupt: INTID {_m.Mailbox[Mb.IrqOther] & 0xFFFFFF}" : "";
                if (got == 0)
                {
                    Report($"virtual timer every {interval} µs", double.NaN, $"no interrupt in {Ns(took)}{other}");
                    continue;
                }
                double late = (double)_m.Mailbox[Mb.IrqLat] / got * 1e9 / _freq;
                double max = (double)_m.Mailbox[Mb.IrqMax] * 1e9 / _freq;
                double overhead = (took - counted) / got;
                Report($"virtual timer every {interval} µs: deadline to handler", late, $"{got} interrupts in {Ns(took)}; latest {Ns(max)}; EL0 lost {Ns(overhead)} an interrupt{other}");
            }
        }

        private (double Host, double Guest) RunTimer(ulong interval, ulong limit, ulong bound)
        {
            _m.Mailbox[Mb.IrqInterval] = interval;
            _m.Mailbox[Mb.IrqLimit] = limit;
            _m.Start(Guest.t_timer, bound);
            return TimeToDone(e =>
            {
                if (e.IsMemory && e.Gpa >= Machine.GicdGpa && e.Gpa < Machine.GicrGpa + 0x2_0000)
                    throw new GuestException($"the GIC is not emulated: {Machine.Describe(e)}");
                return false;
            }, seconds: 20);
        }

        /// <summary>The same functions in this process and at EL0 in the virtual machine.</summary>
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
                ulong guestBuffer = Machine.RamGpa + Machine.BufferOff;
                (string Name, int Fn, ulong A0, ulong A1, ulong A2, ulong Hb0)[] cases =
                [
                    ("dependent multiply (no memory)", Guest.c_alu, 200_000_000UL / (ulong)_scale, 0, 0, 0),
                    ("random reads in 1 MiB", Guest.c_chase, guestBuffer, 1 << 20, 20_000_000UL / (ulong)_scale, (ulong)buffer),
                    ("random reads in 64 MiB", Guest.c_chase, guestBuffer, Machine.BufferSize, 10_000_000UL / (ulong)_scale, (ulong)buffer),
                    ("sequential reads of 64 MiB", Guest.c_seq, guestBuffer, Machine.BufferSize, 32UL / (ulong)_scale, (ulong)buffer),
                ];
                foreach (var (name, fn, a0, a1, a2, hb0) in cases)
                {
                    nint f = (nint)(code + fn);
                    ulong hostA0 = fn == Guest.c_alu ? a0 : hb0;
                    ulong nativeResult = 0;
                    double native = BestHost(3, () => nativeResult = ((delegate* unmanaged<ulong, ulong, ulong, ulong>)f)(hostA0, a1, a2));
                    var (_, vm) = Best(3, () =>
                    {
                        _m.Start(Guest.t_compute, a0, a1, a2, Machine.RamGpa + (ulong)fn);
                        return TimeToDone(null, seconds: 120);
                    });
                    ulong vmResult = _m.Mailbox[Mb.R0];
                    string same = vmResult == nativeResult ? "same result" : $"DIFFERENT RESULTS 0x{nativeResult:x} 0x{vmResult:x}";
                    _results.Add(($"compute: {name}", $"{vm / native:F3}x", $"in the VM {Ms(vm)}, in this process {Ms(native)}; {same}"));
                    Console.WriteLine($"  {name}: in the VM {Ms(vm)}, in this process {Ms(native)} ({vm / native:F3}x); {same}");
                }
            }
            finally
            {
                VirtualFree(code, 0, MemRelease);
            }
        }

        // -------------------------------------------------------------------------------------------------------
        // Helpers

        /// <summary>Runs to done and returns the time by the host's clock and by the guest's (MB_T0 to MB_T1), in ns.</summary>
        private (double Host, double Guest) TimeToDone(Func<Machine.Exit, bool>? onExit, double seconds = 30)
        {
            long t0 = Stopwatch.GetTimestamp();
            _m.RunToDone(onExit, seconds);
            return (Ns(Stopwatch.GetTimestamp() - t0), GuestNs());
        }

        private double GuestNs() => (double)(_m.Mailbox[Mb.T1] - _m.Mailbox[Mb.T0]) * 1e9 / _freq;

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

        private VcpuThread StartVcpu(Action run)
        {
            var t = new VcpuThread(() =>
            {
                Pin(pinVcpu);
                run();
            });
            t.Start();
            return t;
        }

        private static nuint _savedAffinity;

        private static void Pin(int processor)
        {
            if (processor < 0) return;
            _savedAffinity = SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << processor);
        }

        private void Unpin()
        {
            if (pinHost < 0 || _savedAffinity == 0) return;
            SetThreadAffinityMask(GetCurrentThread(), _savedAffinity);
        }
    }

    /// <summary>A thread that runs the virtual processor and keeps what it threw.</summary>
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
