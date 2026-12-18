using System.Runtime.InteropServices;

namespace Rulidot.Host.Test;

[CollectionDefinition(nameof(TaskThreadPoolTests), DisableParallelization = true)]
public sealed class TaskThreadPoolCollection;

/// <summary>
/// Tests for <see cref="TaskThreadPool"/>, the threads for kernel tasks that outlive their machine, and for the task
/// switcher that shares its threads. Each test has a stack size of its own: the pool keeps threads by their stack
/// size, so that no test takes another's.
/// </summary>
[Collection(nameof(TaskThreadPoolTests))]
public class TaskThreadPoolTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static void WaitUntil(Func<bool> condition, string what) => Assert.True(SpinWait.SpinUntil(condition, Timeout), what);

    [Fact]
    public void AThreadWhoseWorkIsDoneTakesTheNextWork()
    {
        const int Stack = 256 * 1024 + 1 * 65536;
        Thread? first = null, second = null;
        using var done = new SemaphoreSlim(0);
        TaskThreadPool.Run(() => { first = Thread.CurrentThread; done.Release(); }, Stack, "test");
        Assert.True(done.Wait(Timeout));
        WaitUntil(() => TaskThreadPool.Waiting(Stack) == 1, "the thread waits for work");
        long started = TaskThreadPool.Started, reused = TaskThreadPool.Reused;

        TaskThreadPool.Run(() => { second = Thread.CurrentThread; done.Release(); }, Stack, "test");
        Assert.True(done.Wait(Timeout));
        Assert.Same(first, second);
        Assert.Equal(started, TaskThreadPool.Started);
        Assert.Equal(reused + 1, TaskThreadPool.Reused);
        // (a thread of another stack size is no thread of this one's)
        Assert.Equal(0, TaskThreadPool.Waiting(Stack + 65536 * 32));
    }

    [Fact]
    public void PrepareStartsWhatIsMissingAndNoMore()
    {
        const int Stack = 256 * 1024 + 2 * 65536;
        TaskThreadPool.Prepare(3, Stack, "test");
        WaitUntil(() => TaskThreadPool.Waiting(Stack) == 3, "three threads wait");
        long started = TaskThreadPool.Started;
        TaskThreadPool.Prepare(2, Stack, "test"); // (as many wait already)
        TaskThreadPool.Prepare(3, Stack, "test");
        Thread.Sleep(50);
        Assert.Equal(started, TaskThreadPool.Started);
        Assert.Equal(3, TaskThreadPool.Waiting(Stack));

        TaskThreadPool.Prepare(5, Stack, "test");
        TaskThreadPool.Prepare(5, Stack, "test"); // (counts those that the first call is starting)
        WaitUntil(() => TaskThreadPool.Waiting(Stack) == 5, "five threads wait");
        Thread.Sleep(50);
        Assert.Equal(started + 2, TaskThreadPool.Started);

        // Five works at once take the five, and start none
        var threads = new System.Collections.Concurrent.ConcurrentBag<Thread>();
        using var release = new ManualResetEventSlim();
        using var running = new CountdownEvent(5);
        for (int i = 0; i < 5; i++)
        {
            TaskThreadPool.Run(() =>
            {
                threads.Add(Thread.CurrentThread);
                running.Signal();
                release.Wait();
            }, Stack, "test");
        }
        Assert.True(running.Wait(Timeout));
        Assert.Equal(started + 2, TaskThreadPool.Started);
        Assert.Equal(5, threads.Distinct().Count());
        release.Set();
        WaitUntil(() => TaskThreadPool.Waiting(Stack) == 5, "the five wait again");
    }

    [Fact]
    public void AThreadThatWaitsTooLongEnds()
    {
        const int Stack = 256 * 1024 + 3 * 65536;
        var timeout = TaskThreadPool.IdleTimeout;
        try
        {
            TaskThreadPool.IdleTimeout = TimeSpan.FromMilliseconds(100);
            Thread? thread = null;
            using var done = new SemaphoreSlim(0);
            TaskThreadPool.Run(() => { thread = Thread.CurrentThread; done.Release(); }, Stack, "test");
            Assert.True(done.Wait(Timeout));
            Assert.True(thread!.Join(Timeout));
            Assert.Equal(0, TaskThreadPool.Waiting(Stack));

            // Work given to one that is about to end is done all the same
            for (int i = 0; i < 20; i++)
            {
                TaskThreadPool.Run(() => done.Release(), Stack, "test");
                Assert.True(done.Wait(Timeout));
                Thread.Sleep(95 + i % 10);
            }
        }
        finally
        {
            TaskThreadPool.IdleTimeout = timeout;
        }
    }

    /// <summary>
    /// A switcher that shares its threads gives them to the pool when the kernel stops, and the next switcher's new
    /// tasks run on them: nothing is started for them.
    /// </summary>
    [Fact]
    public async Task ASwitchersThreadsServeTheNextSwitcher()
    {
        const int Stack = 256 * 1024 + 4 * 65536, Tasks = 6;
        var first = await RunChainAsync(Stack, Tasks);
        WaitUntil(() => TaskThreadPool.Waiting(Stack) >= Tasks - 1, "the first switcher's threads wait");
        Assert.All(first, t => Assert.True(t.IsAlive));
        long started = TaskThreadPool.Started;

        var second = await RunChainAsync(Stack, Tasks);
        Assert.Equal(started, TaskThreadPool.Started);
        Assert.Subset(first.ToHashSet(), second.ToHashSet());
    }

    /// <summary>
    /// A thread that a placed wake-up allowed one processor goes back to the pool with every processor it may run
    /// on: the next machine's task would otherwise be held on that one (its baton takes the thread's processors as
    /// those it may go back to).
    /// </summary>
    [Fact]
    public async Task ASharedThreadLeavesWithItsProcessors()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.ProcessorCount > 1 && TaskSwitcher.CanPlaceTasks, "needs Linux and more than one processor");
        const int Stack = 256 * 1024 + 5 * 65536;
        string all = await RunOnThread(AllowedProcessors);
        Thread? taskThread = null;
        string? whenPlaced = null;
        TaskSwitcher? switcher = null;
        switcher = new TaskSwitcher((prev, next) =>
        {
            taskThread = Thread.CurrentThread;
            // Task 2 hands back and is woken again on the waker's processor, where it stays (one CPU)
            switcher!.SwitchTo(next, prev, 0, 0);
            whenPlaced = AllowedProcessors();
            switcher.SwitchTo(next, prev, 0, 0);
        }, _ => { }, _ => { }, Stack, placeTasks: true, stayPlaced: true, shareThreads: true);
        await RunOnThread(() =>
        {
            switcher.SwitchTo(1, 2, isNew: 1, 0);
            Thread.SpinWait(2000);
            switcher.SwitchTo(1, 2, 0, 0);
            return "";
        });
        Assert.NotEqual(all, whenPlaced);
        switcher.Stop(); // (task 2's stack unwinds, and its thread goes to the pool)
        WaitUntil(() => TaskThreadPool.Waiting(Stack) == 1, "the task's thread waits");

        string? allowed = null;
        Thread? ran = null;
        using var done = new SemaphoreSlim(0);
        TaskThreadPool.Run(() => { ran = Thread.CurrentThread; allowed = AllowedProcessors(); done.Release(); }, Stack, "test");
        Assert.True(done.Wait(Timeout));
        Assert.Same(taskThread, ran);
        Assert.Equal(all, allowed);
    }

    [Fact]
    public void AMachineSharesItsThreadsUnlessItMayRunAVirtualMachine()
    {
        Assert.Equal(TaskThreadPool.Enabled, KernelHost.SharesThreads(GuestCpuHypervisor.Off));
        Assert.False(KernelHost.SharesThreads(GuestCpuHypervisor.Auto));
        Assert.False(KernelHost.SharesThreads(GuestCpuHypervisor.Required));
    }

    // A chain of tasks 2..tasks, each started by the one before and parked; the switcher then stops. Returns the
    // tasks' threads.
    private static async Task<Thread[]> RunChainAsync(int stack, int tasks)
    {
        var threads = new System.Collections.Concurrent.ConcurrentBag<Thread>();
        TaskSwitcher? switcher = null;
        switcher = new TaskSwitcher((prev, next) =>
        {
            threads.Add(Thread.CurrentThread);
            if (next < tasks) switcher!.SwitchTo(next, next + 1, isNew: 1, 0);
            else switcher!.SwitchTo(next, 1, 0, 0);
            switcher.SwitchTo(next, 1, 0, 0);
        }, _ => { }, _ => { }, stack, shareThreads: true);
        await RunOnThread(() =>
        {
            Assert.Equal(tasks, switcher.SwitchTo(1, 2, isNew: 1, 0));
            return "";
        });
        switcher.Stop();
        return [.. threads];
    }

    [DllImport("libc")] private static extern unsafe int sched_getaffinity(int pid, nuint size, ulong* mask);

    private static unsafe string AllowedProcessors()
    {
        ulong* mask = stackalloc ulong[16];
        new Span<ulong>(mask, 16).Clear();
        Assert.True(sched_getaffinity(0, 128, mask) >= 0);
        return string.Join(',', new Span<ulong>(mask, 16).ToArray().Select(w => w.ToString("x")));
    }

    private static Task<string> RunOnThread(Func<string> action)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }, 256 * 1024) { IsBackground = true };
        thread.Start();
        return tcs.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }
}
