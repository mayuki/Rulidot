using System.Runtime.InteropServices;

namespace Rulidot.Host;

/// <summary>
/// What a task's thread waits on while another task runs: one per thread, made on that thread. The thread that
/// hands over calls <see cref="Release"/>, and the owner returns from <see cref="Wait"/>.
/// </summary>
/// <remarks>
/// A waiting task is not resumed soon (the other task runs first, for microseconds or for seconds), so a wait must
/// not spin before it sleeps, and where the woken thread runs matters more than how fast it is woken: the kernel's
/// data is in the caches of the processor that the last task ran on. On Linux the wait is a futex, and the waker
/// first allows the sleeper only the processor it is on itself; the sleeper allows itself its own processors
/// again, so the scheduler can still move whichever task is running: as soon as it runs, or (a baton that stays)
/// at the kernel's first look at its clock half a millisecond after it woke up (<see cref="Settle"/>). Tasks that
/// hand over to each other faster than that stay where they are then, and a hand-over between them is the futex's
/// two system calls and no more: allowing and disallowing processors was two more, half of what a hand-over cost.
/// A task that is about to wait for the host and not for another task allows itself its processors first
/// (<see cref="Unplace"/>). On macOS in efficiency mode, a Mach semaphore lets a task sleep and wake the next
/// task in one call.
/// The portable fallback is a managed semaphore.
///
/// A machine's only CPU has its tasks stay. Those of one CPU among several do not: there the threads of several
/// CPUs run at once, each CPU's on a processor of its own where the system can find one, and a CPU that idles
/// waits inside the kernel, where nothing tells its thread to let go of a processor.
/// </remarks>
internal abstract partial class TaskBaton : IDisposable
{
    /// <summary>The waits of this platform can wake a thread on the waker's processor.</summary>
    public static bool CanPlace => FutexBaton.IsSupported;

    /// <summary>A baton for the calling thread.</summary>
    /// <param name="place">Wake the thread on the processor of the thread that releases it, where the platform can.</param>
    /// <param name="portable">Use the semaphore of every platform, also where there is a better wait.</param>
    /// <param name="stay">A thread woken on the releaser's processor stays there until it has run for a while (<see cref="Settle"/>).</param>
    public static TaskBaton Create(bool place, bool portable = false, bool stay = false)
    {
        if (!portable)
        {
            if (FutexBaton.IsSupported) return new FutexBaton(place, stay);
            if (OperatingSystem.IsMacOS() && MachBaton.TryCreate() is { } mach) return mach;
        }
        return new SemaphoreBaton();
    }

    /// <summary>Lets the owner's <see cref="Wait"/> return (once per wait).</summary>
    /// <param name="here">The owner continues the caller's work: it should run where the caller runs.</param>
    public abstract void Release(bool here);

    /// <summary>Blocks the owner until <see cref="Release"/>.</summary>
    public abstract void Wait();

    /// <summary>Wake the next task and wait for another task to wake the owner.</summary>
    public virtual void HandOverTo(TaskBaton next)
    {
        next.Release(here: true);
        Wait();
    }

    /// <summary>
    /// Called by the owner, now and then while it runs: once it woke up long enough ago, it may run wherever the
    /// system finds best again. Nothing where wake-ups are not placed.
    /// </summary>
    /// <param name="now">The time, in <see cref="System.Diagnostics.Stopwatch"/>'s ticks.</param>
    public virtual void Settle(long now)
    {
    }

    /// <summary>
    /// The owner is about to wait for something that is not a task's hand-over (the host's answer to a request,
    /// a timer): whatever wakes it then is on another processor or none, and it may wake up wherever the system
    /// finds best. Called by the owner. Nothing where wake-ups are not placed.
    /// </summary>
    public virtual void Unplace()
    {
    }

    public virtual void Dispose()
    {
    }

    private sealed class SemaphoreBaton : TaskBaton
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public override void Release(bool here) => _signal.Release();

        public override void Wait() => _signal.Wait();

        public override void Dispose() => _signal.Dispose();
    }

    // Kernel tasks can be parked through many intervening switches. Spinning on each of their host
    // threads competes with the one thread doing useful work. Register the wait and signal the next
    // thread in a single trap so that the kernel can hand over directly.
    private sealed partial class MachBaton(uint semaphore) : TaskBaton
    {
        private const int KernAborted = 14;
        private uint _semaphore = semaphore;

        public static MachBaton? TryCreate()
            => semaphore_create(mach_task_self(), out uint port, 0, 0) == 0 ? new MachBaton(port) : null;

        public override void Release(bool here) => Check(semaphore_signal(_semaphore));

        public override void Wait()
        {
            int result;
            do
            {
                result = semaphore_wait(_semaphore);
            } while (result == KernAborted);
            Check(result);
        }

        public override void HandOverTo(TaskBaton next)
        {
            if (next is not MachBaton other)
            {
                base.HandOverTo(next);
                return;
            }
            int result = semaphore_wait_signal(_semaphore, other._semaphore);
            // The signal was posted even if our wait was interrupted. Never post it twice.
            if (result == KernAborted) Wait();
            else Check(result);
        }

        private static void Check(int result)
        {
            if (result != 0) throw new InvalidOperationException($"Mach task semaphore failed: {result}");
        }

        // The kernel's initial thread does not run through TaskSwitcher's worker cleanup.
        ~MachBaton() => Free();

        public override void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            if (_semaphore == 0) return;
            semaphore_destroy(mach_task_self(), _semaphore);
            _semaphore = 0;
        }

        [LibraryImport("libc")]
        private static partial uint mach_task_self();
        [LibraryImport("libc")]
        private static partial int semaphore_create(uint task, out uint semaphore, int policy, int value);
        [LibraryImport("libc")]
        private static partial int semaphore_destroy(uint task, uint semaphore);
        [LibraryImport("libc")]
        private static partial int semaphore_wait(uint semaphore);
        [LibraryImport("libc")]
        private static partial int semaphore_signal(uint semaphore);
        [LibraryImport("libc")]
        private static partial int semaphore_wait_signal(uint wait, uint signal);
    }

    /// <summary>Linux: a futex word, and the owner's thread ID for sched_setaffinity.</summary>
    private sealed unsafe partial class FutexBaton : TaskBaton
    {
        private const int FutexWaitPrivate = 128, FutexWakePrivate = 129;
        // 1,024 processors, the size of glibc's cpu_set_t
        private const int MaskWords = 16;
        private const nuint MaskBytes = MaskWords * sizeof(ulong);

        // The system call numbers differ between architectures, and libc has no function for futex
        private static readonly (long Futex, long GetTid) s_calls = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (202, 186),
            Architecture.Arm64 => (98, 178),
            _ => (0, 0),
        };

        public static readonly bool IsSupported = Probe();

        // Cleared when the system refuses to move a thread (a sandbox, a processor set that changed): not tried again
        private static volatile bool s_canPlace = true;

        // 0: nothing, 1: released. Alone on its cache line: two threads write it.
        private int* _word = (int*)NativeMemory.AlignedAlloc(64, 64);
        private readonly int _owner;
        // The processors the owner may run on, to go back to after a placed wake-up; null: wake-ups are not placed
        private readonly ulong[]? _allowed;
        private readonly bool _stay;
        // The one processor the owner is allowed since a placed wake-up (-1: all of its own), and when it last
        // woke up while it was. Written by whoever wakes the owner, before the wake-up, and by the owner while it
        // runs.
        private int _placedOn = -1;
        private long _placedAt;
        // For so long a woken task stays where it was woken: tasks that hand over to each other faster than that
        // (a pipe's two ends, a shell and the program it waits for) stay on one processor, with no system call
        // to put them there after the first
        private static readonly long s_settleAfter = System.Diagnostics.Stopwatch.Frequency / 2000;

        public FutexBaton(bool place, bool stay)
        {
            _stay = stay;
            *_word = 0;
            _owner = (int)Syscall(s_calls.GetTid);
            if (!place) return;
            var allowed = new ulong[MaskWords];
            int processors = 0;
            fixed (ulong* mask = allowed)
            {
                if (sched_getaffinity(0, MaskBytes, mask) < 0) return;
            }
            foreach (ulong word in allowed) processors += System.Numerics.BitOperations.PopCount(word);
            if (processors > 1) _allowed = allowed;
        }

        ~FutexBaton() => Free();

        public override void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            NativeMemory.AlignedFree(_word);
            _word = null;
        }

        public override void Release(bool here)
        {
            if (here && _allowed is not null && s_canPlace)
            {
                // The owner sleeps: it wakes up on this processor, behind the caller, which is about to wait itself.
                // (Where it was woken last, and has not run long since, it is allowed just this processor already.)
                int processor = sched_getcpu();
                if ((uint)processor < MaskWords * 64 && processor != _placedOn)
                {
                    ulong* mask = stackalloc ulong[MaskWords];
                    // (word by word: the runtime's clearing of a span is vectors of 256 bits, and what they leave of
                    // the host's vector registers in use costs the system call's set-up after it a tenth of a
                    // microsecond: docs/process-start-performance.md)
                    for (int i = 0; i < MaskWords; i++) mask[i] = 0;
                    mask[processor / 64] = 1UL << (processor % 64);
                    if (sched_setaffinity(_owner, MaskBytes, mask) == 0) _placedOn = processor;
                    else s_canPlace = false;
                }
            }
            Volatile.Write(ref *_word, 1);
            Syscall(s_calls.Futex, _word, FutexWakePrivate, 1, 0, 0, 0);
        }

        public override void Wait()
        {
            // The wait returns early for a signal, or at once when the word is no longer 0
            while (Interlocked.CompareExchange(ref *_word, 0, 1) != 1)
                Syscall(s_calls.Futex, _word, FutexWaitPrivate, 0, 0, 0, 0);
            if (!_stay) Unplace();
            else if (_placedOn >= 0) _placedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public override void Settle(long now)
        {
            if (_placedOn >= 0 && now - _placedAt >= s_settleAfter) Unplace();
        }

        public override void Unplace()
        {
            if (_placedOn < 0) return;
            _placedOn = -1;
            fixed (ulong* mask = _allowed) sched_setaffinity(0, MaskBytes, mask);
        }

        private static bool Probe()
        {
            if (!OperatingSystem.IsLinux() || s_calls.Futex == 0) return false;
            try
            {
                // Both calls work (a sandbox may refuse them): a wake-up of nobody, and this thread's ID
                int word = 0;
                return Syscall(s_calls.Futex, &word, FutexWakePrivate, 1, 0, 0, 0) == 0 && Syscall(s_calls.GetTid) > 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        // syscall(number, ...): the arguments of futex(uaddr, op, val, timeout, uaddr2, val3)
        [LibraryImport("libc", EntryPoint = "syscall")]
        private static partial long Syscall(long number, int* address, int operation, int value, nint timeout, nint address2, int value3);

        [LibraryImport("libc", EntryPoint = "syscall")]
        private static partial long Syscall(long number);

        [LibraryImport("libc")]
        private static partial int sched_getcpu();

        [LibraryImport("libc")]
        private static partial int sched_getaffinity(int thread, nuint size, ulong* mask);

        [LibraryImport("libc")]
        private static partial int sched_setaffinity(int thread, nuint size, ulong* mask);
    }
}
