// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using static Rulidot.GuestCpu.AppleHypervisor;

namespace Rulidot.GuestCpu;

// Lanes: in the efficiency mode a thread that runs the guest's code runs a virtual processor of its own, which it made
// at its first run, instead of handing the run to the processor's thread and sleeping until that thread wakes it. A
// run is then one exit, the HVC by which the code at EL1 parks once it has written the box's word, and no thread is
// woken: a system call takes 0.8 µs where a hand-over takes 5.4, and no core waits for the other side as in the latency
// mode (docs/guest-cpu-engine.md, The guest's code unchanged on macOS).
//
// The lanes of a CPU's processor share its code, its box and its tables, and run one at a time, as the kernel's tasks
// of the CPU do; the code at EL1 keeps nothing but what is in the box, so any of them goes on from where another
// left. A lane is set up for the processor whose code it runs (its registers of the system, and the start of the code,
// which forgets every translation), again whenever its thread runs another CPU's. What the framework keeps of an
// interrupt and of the timer is the lane's own, and is kept with it.
//
// A lane is the thread's, and none other can destroy it: the thread does as it ends (AppleHypervisor.NewThreadLane).
// The process has 64 processors, and a thread that finds none left for it hands its runs over to the processor's
// thread, which each CPU has as ever, and asks again now and then. The two kinds share the box, so the processor's
// thread goes on only for a run that is handed over to it, and a lane runs only once that thread sleeps.
internal sealed unsafe partial class AppleProcessor
{
    /// <summary>Whether the efficiency mode has lanes: RULIDOT_CPU_HVF_LANES=0 says not. (Tests set it.)</summary>
    internal static bool LanesOn = Environment.GetEnvironmentVariable("RULIDOT_CPU_HVF_LANES") != "0";

    /// <summary>(For tests) whether the calling thread takes no lane, as one that the process had none left for.</summary>
    [ThreadStatic] internal static bool NoLaneHere;

    // (the calling thread's lane, as AppleHypervisor.ThreadLane has it; when it was last refused one, in ms)
    [ThreadStatic] private static ulong* t_lane;
    [ThreadStatic] private static long t_refused;
    private const int AskAgainMs = 100;

    private readonly bool _laned;
    private readonly ulong _serial;
    // The run that was last handed over to the processor's thread (its turn); whether that thread sleeps
    private ulong _handedOver;
    private int _parked;

    /// <summary>Runs by lanes; lanes set up for this processor; refusals of a lane, of the process's last processor.</summary>
    public long LaneRuns, LaneSetUps, LaneRefusals;

    /// <summary>Whether a thread that runs the guest's code runs it by a processor of its own where it can.</summary>
    public bool Laned => _laned;

    /// <summary>The calling thread's lane, made if it has none, set up for this processor; null: none can be had.</summary>
    private ulong* TakeLane()
    {
        ulong* lane = t_lane;
        if (lane == null)
        {
            if (NoLaneHere) return null;
            // (a lane made by another load of the kernel's assembly is the thread's all the same)
            lane = ThreadLane();
            if (lane == null)
            {
                long now = Environment.TickCount64;
                if (t_refused != 0 && now - t_refused < AskAgainMs) return null;
                lane = NewThreadLane();
                if (lane == null)
                {
                    t_refused = now;
                    LaneRefusals++;
                    return null;
                }
                t_refused = 0;
            }
            t_lane = lane;
        }
        if (lane[LaneOwner] != _serial)
        {
            SetUp(lane[LaneVcpu]);
            lane[LaneOwner] = _serial;
            lane[LaneInterrupt] = lane[LaneMasked] = 0;
            LaneSetUps++;
        }
        return lane;
    }

    /// <summary>Waits until the processor's thread sleeps: the run that was handed over to it before has ended, and its code no longer looks at the box.</summary>
    private void ProcessorParked()
    {
        if (Volatile.Read(ref _parked) != 0) return;
        var spin = new SpinWait();
        while (Volatile.Read(ref _parked) == 0)
        {
            if (_failure is { } failure) throw new InvalidOperationException($"the guest's code in a virtual machine: {failure}");
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    /// <summary>Whether the box's run is one that was handed over to the processor's thread, and has not ended.</summary>
    private bool HandedOver()
    {
        ulong go = Volatile.Read(ref *(ulong*)(_box + BoxGo));
        return go != Volatile.Read(ref *(ulong*)(_box + BoxDone)) && go == Volatile.Read(ref _handedOver);
    }

    /// <summary>
    /// The run that <see cref="Post"/> asked for, by the calling thread's lane: until its code at EL1 has written the
    /// box's word and parks (an HVC), which is where it returns.
    /// </summary>
    private void RunHere(ulong* lane, uint* interrupt)
    {
        ulong processor = lane[LaneVcpu];
        var exit = (Exit*)lane[LaneExit];
        ulong turn = _turn;
        while (true)
        {
            if (lane[LaneInterrupt] != 0) hv_vcpu_set_pending_interrupt(processor, 0, 1);
            int result = hv_vcpu_run(processor);
            if (result != 0) throw LaneFailure(lane, $"hv_vcpu_run failed ({unchecked((uint)result):x})");
            uint reason = exit->Reason;
            if (reason == ExitTimer)
            {
                // (as on the processor's thread, with no engine that sleeps to wake ahead of the end)
                lane[LaneMasked] = 1;
                Stops++;
                ulong end = *(ulong*)(_box + BoxEnd), at;
                hv_vcpu_get_sys_reg(processor, CntvCval, &at);
                if (at >= end || (interrupt != null && Volatile.Read(ref *interrupt) != 0)) { lane[LaneInterrupt] = 1; continue; }
                hv_vcpu_set_sys_reg(processor, CntvCval, interrupt == null ? end : Math.Min(end, at + s_poll));
                hv_vcpu_set_vtimer_mask(processor, 0);
                lane[LaneMasked] = 0;
                continue;
            }
            if (reason == ExitCanceled) { lane[LaneInterrupt] = 1; continue; }
            if (reason == ExitException && Written(exit->Syndrome, exit->PhysicalAddress)) continue;
            if (reason != ExitException || exit->Syndrome >> 26 != 0x16)
                throw LaneFailure(lane, $"an exit of reason {reason}, syndrome {exit->Syndrome:x}, address {exit->VirtualAddress:x} ({exit->PhysicalAddress:x})");
            uint call = (uint)exit->Syndrome & 0xFFFF;
            if (call == CallPark)
            {
                // (the code parks once it has written the box's word; and only then, as nothing would wake it)
                if (Volatile.Read(ref *(ulong*)(_box + BoxDone)) == turn) return;
            }
            else if (call == CallInterrupt)
            {
                Interrupts++;
                lane[LaneInterrupt] = 0;
                if (lane[LaneMasked] != 0) hv_vcpu_set_vtimer_mask(processor, 0);
                lane[LaneMasked] = 0;
            }
            else if (call != CallWake) // (the engine does not sleep: nobody to wake)
                throw LaneFailure(lane, call == CallQuit ? "the processor quit" : "an exception in the machine's own code");
        }
    }

    private InvalidOperationException LaneFailure(ulong* lane, string why)
    {
        ulong pc, esr, far, elr, failed = lane[LaneVcpu];
        hv_vcpu_get_reg(failed, RegPc, &pc);
        hv_vcpu_get_sys_reg(failed, Esr, &esr);
        hv_vcpu_get_sys_reg(failed, Far, &far);
        hv_vcpu_get_sys_reg(failed, Elr, &elr);
        lane[LaneOwner] = 0; // (set up again before it runs again)
        return new InvalidOperationException($"the guest's code in a virtual machine: {why} at {pc:x} (ESR_EL1 {esr:x}, FAR_EL1 {far:x}, ELR_EL1 {elr:x})");
    }
}
