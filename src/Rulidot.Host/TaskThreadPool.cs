namespace Rulidot.Host;

/// <summary>
/// Threads for the kernel's tasks that outlive the machine they ran for. A task's stack is a thread of the host's
/// (<see cref="TaskSwitcher"/>), and a machine has a thread for each of its tasks: a boot starts them as its tasks
/// come, a restore all at once, since every task of a snapshot starts again on a fresh stack (some thirty for the
/// base shell, whose starts were a third of a restore's time in the Native AOT executable: docs/architecture.md,
/// Start-up). The threads a machine lets go of, because it has <see cref="TaskSwitcher.MaxIdleThreads"/> idle ones
/// already or because it has stopped, wait here for the next machine of the process instead of ending, and a
/// restore has the threads it will need started ahead (<see cref="Prepare"/>), on a thread of its own, while it puts
/// the snapshot's memory in place.
/// </summary>
/// <remarks>
/// Threads wait by their stack size, the one that came last first out (its stack is the likeliest to be in the
/// caches), at most <see cref="MaxWaiting"/> of a size and for <see cref="IdleTimeout"/> at most: more, or longer,
/// end. A thread is given its next work with nothing of its last machine's: the task switcher clears what it keeps
/// of a thread and gives it back the processors it may run on (a placed wake-up allows it one) before the thread
/// leaves it. The threads of a machine whose CPU may run the guest's code in a virtual machine are not given here
/// (<see cref="KernelHost.SharesThreads"/>): a hypervisor ties things to a thread (a virtual processor of its own on
/// macOS, a placement on Windows on arm64), and those threads end with their machine as ever.
/// RULIDOT_TASK_POOL=0 keeps every thread to its machine, and starts none ahead.
/// </remarks>
internal static class TaskThreadPool
{
    /// <summary>How many threads of one stack size wait at most; more end.</summary>
    public const int MaxWaiting = 64;

    /// <summary>How long a thread waits for work before it ends (tests make it shorter).</summary>
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether threads are kept for other machines and started ahead (RULIDOT_TASK_POOL=0 says not).</summary>
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("RULIDOT_TASK_POOL") != "0";

    private sealed class Worker(int stackSize)
    {
        public readonly int StackSize = stackSize;
        public readonly SemaphoreSlim Go = new(0, 1);
        // The work it is given; null for a thread that is started ahead and waits first
        public Action? Work;
    }

    private static readonly Lock s_lock = new();
    // The threads that wait, the last to come at the end
    private static readonly List<Worker> s_waiting = [];
    // The threads that Prepare is starting and that do not wait yet, by stack size
    private static readonly Dictionary<int, int> s_starting = [];
    private static long s_started, s_reused;

    /// <summary>The threads started here since the process started.</summary>
    public static long Started => Interlocked.Read(ref s_started);

    /// <summary>The works given to a thread that waited here.</summary>
    public static long Reused => Interlocked.Read(ref s_reused);

    /// <summary>The threads of a stack size that wait for work.</summary>
    public static int Waiting(int stackSize)
    {
        lock (s_lock) return CountWaiting(stackSize);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a thread of <paramref name="stackSize"/> bytes of stack: one that waits here,
    /// or a new one (named <paramref name="name"/>). When the work returns, the thread waits here for the next.
    /// </summary>
    /// <exception cref="OutOfMemoryException">No thread could be started.</exception>
    public static void Run(Action work, int stackSize, string name)
    {
        Worker? waiting = null;
        lock (s_lock)
        {
            for (int i = s_waiting.Count - 1; i >= 0; i--)
            {
                if (s_waiting[i].StackSize != stackSize) continue;
                waiting = s_waiting[i];
                s_waiting.RemoveAt(i);
                break;
            }
        }
        if (waiting is not null)
        {
            Interlocked.Increment(ref s_reused);
            waiting.Work = work;
            waiting.Go.Release();
            return;
        }
        Start(new Worker(stackSize) { Work = work }, name);
    }

    /// <summary>
    /// Has <paramref name="count"/> threads of <paramref name="stackSize"/> bytes of stack wait here (at most
    /// <see cref="MaxWaiting"/>): those that are missing, counting those that wait already and those that an earlier
    /// call is starting, are started on a thread of its own, and this returns at once. The work that is given a
    /// thread meanwhile takes one that waits, or starts its own.
    /// </summary>
    public static void Prepare(int count, int stackSize, string name)
    {
        if (!Enabled || count <= 0) return;
        int missing;
        lock (s_lock)
        {
            int starting = s_starting.GetValueOrDefault(stackSize);
            missing = Math.Min(count, MaxWaiting) - CountWaiting(stackSize) - starting;
            if (missing <= 0) return;
            s_starting[stackSize] = starting + missing;
        }
        // (one starter: starts side by side, on two or three threads, made a restore no shorter)
        var starter = new Thread(() =>
        {
            for (int i = 0; i < missing; i++)
            {
                try
                {
                    Start(new Worker(stackSize), name);
                }
                catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
                {
                    // (the system gives no more threads: those that are not started are not waited for)
                    lock (s_lock) s_starting[stackSize] -= missing - i;
                    return;
                }
            }
            StartTrace.Mark($"threads: {missing} of {stackSize >> 20} MiB started ahead");
        }, 256 * 1024)
        {
            IsBackground = true,
            Name = "kernel task starter",
        };
        try
        {
            starter.Start();
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
        {
            lock (s_lock) s_starting[stackSize] -= missing;
        }
    }

    private static void Start(Worker worker, string name)
    {
        var thread = new Thread(() => Loop(worker), worker.StackSize)
        {
            IsBackground = true,
            Name = name,
        };
        thread.Start();
        Interlocked.Increment(ref s_started);
    }

    // A thread's life: its work, then waiting here for the next, until it is not needed
    private static void Loop(Worker worker)
    {
        bool prepared = worker.Work is null;
        while (true)
        {
            if (worker.Work is { } work)
            {
                worker.Work = null;
                work();
            }
            lock (s_lock)
            {
                if (prepared)
                {
                    s_starting[worker.StackSize]--;
                    prepared = false;
                }
                if (CountWaiting(worker.StackSize) >= MaxWaiting) return;
                s_waiting.Add(worker);
            }
            // A thread that is taken as its wait ends has its work on the way: it waits for it again
            while (!worker.Go.Wait(IdleTimeout))
            {
                lock (s_lock)
                {
                    if (s_waiting.Remove(worker)) return;
                }
            }
        }
    }

    private static int CountWaiting(int stackSize)
    {
        int count = 0;
        foreach (var worker in s_waiting)
            if (worker.StackSize == stackSize) count++;
        return count;
    }
}
