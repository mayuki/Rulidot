using System.Runtime.InteropServices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Runtime.Test;

/// <summary>
/// The waits and notifies of a shared memory (<see cref="AtomicWaiters"/>), which an SMP kernel's CPUs, each an instance
/// of the module on a thread of its own, order their work with. A wait is a futex where there are futexes and queues in
/// a table of waiters elsewhere: the table is tested on every platform.
/// </summary>
public sealed unsafe class AtomicWaitTests : IDisposable
{
    private readonly byte* _memory = (byte*)NativeMemory.AllocZeroed(4096);

    public void Dispose() => NativeMemory.Free(_memory);

    private delegate int Wait(int* address, int expected, long timeout);

    /// <summary>The wait as compiled code calls it, or the table's.</summary>
    private static Wait WaitOf(bool queued) => queued ? AtomicWaiters.WaitQueued : static (address, expected, timeout) => WasmOps.AtomicWait32((byte*)address, expected, timeout);

    private int Notify(int offset, int count) => WasmOps.AtomicNotify(_memory + offset, count);

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AWaitComparesFirstAndTimesOut(bool queued)
    {
        var wait = WaitOf(queued);
        int* word = (int*)(_memory + 64);
        *word = 7;
        // Another value than the expected one: without waiting
        Assert.Equal(AtomicWaiters.NotEqual, wait(word, 8, -1));
        // The expected value and nobody to notify
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(AtomicWaiters.TimedOut, wait(word, 7, 20_000_000));
        Assert.InRange(sw.ElapsedMilliseconds, 15, 2000);
        Assert.Equal(AtomicWaiters.TimedOut, wait(word, 7, 0));
        // (one below a millisecond is spent yielding, in the table: the platform's waits count in milliseconds)
        sw.Restart();
        Assert.Equal(AtomicWaiters.TimedOut, wait(word, 7, 200_000));
        Assert.InRange(sw.Elapsed.TotalMilliseconds, 0.15, 1000);
        // Nobody waits: nobody is woken
        Assert.Equal(0, Notify(64, 5));
    }

    [Fact]
    public void AnUnalignedWordTraps()
    {
        Assert.Contains("unaligned", Assert.Throws<WasmTrapException>(() => WasmOps.AtomicWait32(_memory + 2, 0, 0)).Message);
        Assert.Contains("unaligned", Assert.Throws<WasmTrapException>(() => Notify(6, 1)).Message);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void ANotifyWakesAsManyWaitersAsAsked(bool queued)
    {
        var wait = WaitOf(queued);
        int[] results = new int[3];
        var threads = new Thread[3];
        for (int i = 0; i < threads.Length; i++)
        {
            int n = i;
            // Two wait at 128, one at 136
            threads[i] = new Thread(() => results[n] = wait((int*)(_memory + (n == 2 ? 136 : 128)), 0, 30_000_000_000L)) { IsBackground = true };
            threads[i].Start();
        }

        // One of the two at 128, once it waits; a notify elsewhere wakes neither
        int woken = 0;
        for (int tries = 0; tries < 2000 && woken == 0; tries++)
        {
            Assert.Equal(0, Notify(256, 10));
            woken = Notify(128, 1);
            if (woken == 0) Thread.Sleep(1);
        }
        Assert.Equal(1, woken);
        // Then all that are left there, which is one (it may not wait yet; the count is unsigned)
        woken = 0;
        for (int tries = 0; tries < 2000 && woken == 0; tries++)
        {
            woken = Notify(128, -1);
            if (woken == 0) Thread.Sleep(1);
        }
        Assert.Equal(1, woken);
        Assert.True(threads[0].Join(10_000) && threads[1].Join(10_000));
        Assert.Equal([AtomicWaiters.Ok, AtomicWaiters.Ok], results[..2]);

        // The waiter at 136 is still there
        Assert.False(threads[2].Join(20));
        for (int tries = 0; tries < 2000 && Notify(136, 1) == 0; tries++) Thread.Sleep(1);
        Assert.True(threads[2].Join(10_000));
        Assert.Equal(AtomicWaiters.Ok, results[2]);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void AStoreBeforeTheNotifyIsNotMissedByAWaiter(bool queued)
    {
        // The pattern of every lock: wait while the word is 0; another thread stores 1 and notifies. Whichever comes
        // first, the waiter returns: woken, or because the word is not 0 any more
        var wait = WaitOf(queued);
        int* word = (int*)(_memory + 192);
        for (int round = 0; round < 300; round++)
        {
            Volatile.Write(ref *word, 0);
            int result = -1;
            var waiter = new Thread(() => result = wait((int*)(_memory + 192), 0, 30_000_000_000L)) { IsBackground = true };
            waiter.Start();
            if (round % 3 == 1) Thread.Yield();
            if (round % 3 == 2) Thread.SpinWait(round * 20);
            Interlocked.Exchange(ref *word, 1);
            Notify(192, 1);
            Assert.True(waiter.Join(10_000), $"round {round}: the waiter was not woken");
            Assert.InRange(result, AtomicWaiters.Ok, AtomicWaiters.NotEqual);
        }
    }

    /// <summary>
    /// The waits of one memory are ended by a thread that knows none of their words, and another memory's go on
    /// (the host takes a machine apart whose CPUs idle, while another machine of the process runs).
    /// </summary>
    [Fact]
    public unsafe void TheWaitsOfOneMemoryEndAndAnothersGoOn()
    {
        const int size = 4096;
        nint first = (nint)NativeMemory.AllocZeroed(2 * size), second = first + size;
        // The first word and the last of the first memory, and the first of the second, which is right behind it
        nint[] words = [first, first + size - 8, first + 64, second];
        var results = new int[words.Length];
        var waiters = words.Select((word, n) => new Thread(() => results[n] = AtomicWaiters.WaitQueued((int*)word, 0, -1)) { IsBackground = true }).ToArray();
        Array.Fill(results, -1);
        foreach (var waiter in waiters) waiter.Start();

        // (they may not all wait yet)
        int ended = 0;
        for (int tries = 0; tries < 5000 && ended < 3; tries++)
        {
            ended += AtomicWaiters.EndQueuedWaits((void*)first, size);
            if (ended < 3) Thread.Sleep(1);
        }
        Assert.Equal(3, ended);
        for (int n = 0; n < 3; n++)
        {
            Assert.True(waiters[n].Join(10_000), $"the waiter at word {n} was not woken");
            Assert.Equal(AtomicWaiters.Ok, results[n]);
            Assert.Equal(-1, *(int*)words[n]);
        }
        Assert.Equal(0, AtomicWaiters.EndQueuedWaits((void*)first, size));

        // The other memory's waiter is still there, and its word is as it was
        Assert.False(waiters[3].Join(50));
        Assert.Equal(0, *(int*)second);
        for (int tries = 0; tries < 5000 && AtomicWaiters.Notify((void*)second, 1) == 0; tries++) Thread.Sleep(1);
        Assert.True(waiters[3].Join(10_000), "the other memory's waiter was not woken");
        NativeMemory.Free((void*)first);
    }
}
