using System.Buffers.Binary;
using Rulidot.Kernel.Modules.Vsock;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotVsockDriverTests
{
    // Check every Linux delegate against the same ABI as the linker. The two CPU instances
    // share these simulated kernel queues, but only the primary has a host binding.
    private sealed class Transport
    {
        public readonly Queue<byte[]> FromHost = new();
        public readonly LinkedList<long> Tx = new();
        public readonly List<long> Consumed = [];
        public readonly List<int> Delivered = [], RxDelays = [];
        public readonly List<string> Released = [];
        public int TxWork, Dropped;
        public bool NoMemory, Busy;
        public int RequestError, RegisterError;

        public RulidotVsockDriver Bind(bool primary = true)
        {
            var driver = VsockProvider.Open();
            var exports = new Dictionary<string, Delegate>
            {
                ["prepare"] = new Func<int>(() => 0),
                ["release"] = new Action(() => Released.Add("free")),
                ["request"] = new Func<int>(() => RequestError),
                ["unrequest"] = new Action(() => Released.Add("irq")),
                ["register_transport"] = new Func<int>(() => RegisterError),
                ["queued"] = new Func<int>(() => Tx.Count),
                ["enqueue"] = new Action<long, int>((skb, first) =>
                {
                    if (first != 0) Tx.AddFirst(skb);
                    else Tx.AddLast(skb);
                }),
                ["dequeue"] = new Func<long>(() =>
                {
                    if (Tx.First is not { } node) return 0;
                    Tx.RemoveFirst();
                    return node.Value;
                }),
                ["queue_tx"] = new Action(() => TxWork++),
                ["queue_rx"] = new Action<int>(RxDelays.Add),
                ["length"] = new Func<long, int>(skb => skb == 1 ? 0 : 3),
                ["header"] = new Func<long, long>(skb => skb),
                ["payload"] = new Func<long, long>(skb => skb == 1 ? throw new Exception("Empty packet") : 64),
                ["consume"] = new Action<long>(Consumed.Add),
                ["alloc"] = new Func<int, long>(_ => NoMemory ? 0 : 8),
                ["drop"] = new Action<long>(_ => Dropped++),
                ["deliver"] = new Action<long, int>((_, size) => Delivered.Add(size)),
            };
            Delegate Resolve(string name) => exports[name[(VsockProvider.ImportModule.Length + 1)..]];
            VsockProvider.CheckExports((name, type) => Assert.Equal(type, Resolve(name).GetType()));
            driver.BindExports(Resolve);
            if (primary) driver.BindHostServices(Host);
            return driver;
        }

        internal Delegate Host(string name) => name switch
        {
            "Init" => new Func<int, int, int>((cid, max) => (cid, max) == (3, 128) ? 0 : -19),
            "Keep" => new Func<int, int, int>((guest, host) => (guest, host) == (1725, 564) ? 1 : 0),
            "Send" => new Func<ReadOnlySpan<byte>, ReadOnlySpan<byte>, int>((header, payload) =>
            {
                Assert.Equal(44, header.Length);
                Assert.Equal(header[0] == 1 ? 0 : 3, payload.Length);
                if (payload.Length != 0) Assert.True(payload.SequenceEqual("abc"u8));
                return Busy ? -11 : 0;
            }),
            "RxLength" => new Func<int>(() => FromHost.TryPeek(out var packet) ? packet.Length : 0),
            "Receive" => new Func<Span<byte>, int>(destination =>
            {
                byte[] packet = FromHost.Dequeue();
                if (!destination.IsEmpty) packet.CopyTo(destination);
                return packet.Length;
            }),
            _ => throw new MissingMethodException(name),
        };
    }

    [Theory]
    [InlineData(-16, 0, "free")]
    [InlineData(0, -12, "irq,free")]
    [InlineData(0, 0, "")]
    public void InitUnwindsOnlyAcquiredResources(int request, int register, string released)
    {
        var t = new Transport { RequestError = request, RegisterError = register };
        Assert.Equal(request != 0 ? request : register, t.Bind().Init(3, 128));
        Assert.Equal(released, string.Join(',', t.Released));
        Assert.Equal(released == "" ? new[] { 0 } : [], t.RxDelays);
    }

    [Fact]
    public void ADisabledDeviceNeedsNoLinuxCallsAndRestoreUsesFreshServices()
    {
        var driver = VsockProvider.Open();
        var transport = new Transport();
        driver.BindHostServices(transport.Host);
        Assert.Equal(-19, driver.Init(3, 0));
        driver.Close();
        Assert.Throws<InvalidOperationException>(() => driver.Keep(1725, 564));
        var restored = transport.Bind();
        Assert.Equal(1, restored.Keep(1725, 564));
        Assert.Equal(0, restored.Keep(1726, 564));
    }

    [Fact]
    public unsafe void TransmitChecksTheFullMemory64AddressAndBothBufferLengths()
    {
        var t = new Transport();
        var driver = t.Bind();
        byte[] memory = new byte[66];
        fixed (byte* ptr = memory)
        {
            driver.Attach((nint)ptr, (ulong)memory.Length);
            Assert.Throws<InvalidOperationException>(() => driver.Transmit((1L << 32) + 2, 0, 0));
            Assert.Throws<InvalidOperationException>(() => driver.Transmit(23, 0, 0)); // 43 header bytes left
            Assert.Throws<InvalidOperationException>(() => driver.Transmit(2, 3, 0)); // 2 payload bytes left
            Assert.Empty(t.Consumed);
            driver.Close();
        }
    }

    [Fact]
    public unsafe void SecondaryDefersToPrimaryAndBackpressurePreservesOrder()
    {
        var t = new Transport { Busy = true };
        var primary = t.Bind();
        var secondary = t.Bind(primary: false);
        byte[] memory = new byte[128];
        memory[1] = 1;
        "abc"u8.CopyTo(memory.AsSpan(64));
        fixed (byte* ptr = memory)
        {
            primary.Attach((nint)ptr, (ulong)memory.Length);
            primary.Transmit(1, 0, 0);
            secondary.Transmit(2, 3, 1);
            Assert.Equal(1, t.TxWork);
            primary.Drain();
            Assert.Empty(t.Consumed);
            Assert.Equal([1L, 2L], t.Tx);
            t.Busy = false;
            primary.Transmit(3, 3, 0);
            primary.Interrupt();
            Assert.Equal(2, t.TxWork);
            Assert.Equal([0], t.RxDelays);
            primary.Drain();
            primary.Transmit(4, 3, 0);
            Assert.Equal([1L, 2L, 3L, 4L], t.Consumed);
            Assert.Empty(t.Tx);
            primary.Close();
        }
    }

    [Fact]
    public unsafe void ReceiveRetriesWithoutDequeueAndCountsMalformedPacketsAgainstBudget()
    {
        var t = new Transport { NoMemory = true };
        var driver = t.Bind();
        t.FromHost.Enqueue(new byte[43]);
        t.FromHost.Enqueue(new byte[129]);
        t.FromHost.Enqueue(new byte[45]); // Header claims zero payload.
        byte[] valid = new byte[47];
        BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(24), 3);
        t.FromHost.Enqueue(valid);
        for (int i = 0; i < 63; i++) t.FromHost.Enqueue(new byte[44]);
        byte[] memory = new byte[256];
        fixed (byte* ptr = memory)
        {
            driver.Attach((nint)ptr, (ulong)memory.Length);
            driver.Receive(128);
            Assert.Equal(65, t.FromHost.Count);
            Assert.Equal([10], t.RxDelays);
            t.NoMemory = false;
            driver.Receive(128);
            Assert.Equal(1, t.Dropped);
            Assert.Equal(63, t.Delivered.Count);
            Assert.Equal(3, t.Delivered[0]);
            Assert.Single(t.FromHost);
            Assert.Equal([10, 0], t.RxDelays);
            driver.Receive(128);
            Assert.Empty(t.FromHost);
            Assert.Equal(64, t.Delivered.Count);
            driver.Close();
        }
    }
}
