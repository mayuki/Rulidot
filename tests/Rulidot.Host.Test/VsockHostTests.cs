using System.Collections.Concurrent;
using System.Text;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>The host's end of virtio-vsock, against a scripted guest.</summary>
public class VsockHostTests
{
    private const uint GuestPort = 5000;

    private sealed class FakeGuest
    {
        public readonly BlockingCollection<byte[]> FromHost = [];
        public readonly VsockHost Host;

        public FakeGuest(uint bufferSize = 256 * 1024)
        {
            Host = new VsockHost(FromHost.Add, _ => { }, bufferSize);
            Host.DeviceReady(3, 65536);
        }

        public (VsockHeader Header, byte[] Payload) Next()
        {
            Assert.True(FromHost.TryTake(out var p, TimeSpan.FromSeconds(10)), "no packet from the host");
            var h = VsockHeader.Read(p);
            return (h, p[VsockHeader.Size..]);
        }

        public bool Idle() => !FromHost.TryTake(out _, TimeSpan.FromMilliseconds(100));

        public void Send(uint hostPort, ushort op, uint flags = 0, uint bufAlloc = 256 * 1024, uint fwdCnt = 0, byte[]? payload = null, uint guestPort = GuestPort)
            => Host.Receive(new VsockHeader(3, 2, guestPort, hostPort, 0, VsockHeader.TypeStream, op, flags, bufAlloc, fwdCnt).Encode(payload));
    }

    private static async Task<(FakeGuest, VsockConnection, uint)> ConnectedAsync(uint guestBuffer = 256 * 1024)
    {
        var guest = new FakeGuest();
        var connecting = guest.Host.ConnectAsync(GuestPort, cancellationToken: TestContext.Current.CancellationToken);
        var (request, _) = guest.Next();
        Assert.Equal(VsockHeader.OpRequest, request.Op);
        Assert.Equal(GuestPort, request.DstPort);
        Assert.True(request.SrcPort >= 49152);
        guest.Send(request.SrcPort, VsockHeader.OpResponse, bufAlloc: guestBuffer);
        return (guest, await connecting, request.SrcPort);
    }

    [Fact]
    public async Task DataFlowsWithinTheGuestsCredit()
    {
        var (guest, connection, hostPort) = await ConnectedAsync(guestBuffer: 1000);
        var write = connection.WriteAsync(new byte[2500], TestContext.Current.CancellationToken);

        int SentData()
        {
            int total = 0;
            while (guest.FromHost.TryTake(out var p, TimeSpan.FromMilliseconds(200)))
            {
                var h = VsockHeader.Read(p);
                if (h.Op == VsockHeader.OpRw) total += (int)h.Length;
            }
            return total;
        }

        Assert.Equal(1000, SentData()); // then a CREDIT_REQUEST, never more data
        Assert.False(write.IsCompleted);
        guest.Send(hostPort, VsockHeader.OpCreditUpdate, bufAlloc: 1000, fwdCnt: 1000);
        Assert.Equal(1000, SentData());
        guest.Send(hostPort, VsockHeader.OpCreditUpdate, bufAlloc: 1000, fwdCnt: 2000);
        Assert.Equal(500, SentData());
        await write.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadsEndWhenTheGuestShutsDown()
    {
        var (guest, connection, hostPort) = await ConnectedAsync();
        guest.Send(hostPort, VsockHeader.OpRw, payload: "hello"u8.ToArray());
        guest.Send(hostPort, VsockHeader.OpRw, payload: " world"u8.ToArray());
        var buffer = new byte[64];
        var text = new StringBuilder();
        int n;
        guest.Send(hostPort, VsockHeader.OpShutdown, VsockHeader.ShutdownSend);
        while ((n = await connection.ReadAsync(buffer, TestContext.Current.CancellationToken)) > 0) text.Append(Encoding.ASCII.GetString(buffer, 0, n));
        Assert.Equal("hello world", text.ToString());

        // The host closes too: SHUTDOWN both ways, then the guest's RST ends the connection cleanly
        connection.Close();
        var (shutdown, _) = guest.Next();
        Assert.Equal(VsockHeader.OpShutdown, shutdown.Op);
        Assert.Equal(VsockHeader.ShutdownReceive | VsockHeader.ShutdownSend, shutdown.Flags);
        guest.Send(hostPort, VsockHeader.OpRst);
        Assert.Equal(VsockCloseReason.Closed, await connection.Closed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheSendServiceCopiesOnlyThePayloadAndReusesStorage()
    {
        var (guest, connection, hostPort) = await ConnectedAsync();
        using var memory = LinearMemory.Allocate(1);
        var device = new VsockDevice(true, _ => { }) { PacketFromGuest = guest.Host.Receive };
        var h = new VsockHeader(3, 2, GuestPort, hostPort, 0, VsockHeader.TypeStream, VsockHeader.OpRw, 0, 65536, 0);
        var payload = "forty-one bytes do not fill a pool bucket"u8.ToArray();
        memory.Write(0, h.Encode(payload).AsSpan(0, VsockHeader.Size));
        memory.Write(1024, payload);
        device.Send(memory.GetSpan(0, VsockHeader.Size), memory.GetSpan(1024, payload.Length));
        memory.GetSpan(1024, payload.Length).Clear(); // the guest can immediately overwrite the source
        var buffer = new byte[128];
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(5, await connection.ReadAsync(buffer.AsMemory(0, 5), ct));
        Assert.Equal(payload.Length - 5, await connection.ReadAsync(buffer.AsMemory(5), ct));
        Assert.Equal(payload, buffer[..payload.Length]);

        // The reader drains each packet synchronously. Stay below the threshold for credit updates.
        long start = GC.GetAllocatedBytesForCurrentThread();
        int read = 0;
        for (int i = 0; i < 512; i++)
        {
            device.Send(memory.GetSpan(0, VsockHeader.Size), memory.GetSpan(1024, payload.Length));
            read += await connection.ReadAsync(buffer, ct);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(512 * payload.Length, read);
        Assert.True(allocated < 8192, $"Allocated {allocated} bytes for 512 small packets");
    }

    [Fact]
    public async Task CancellingOneReaderLeavesTheOthersAndLaterReadsAlone()
    {
        var (guest, connection, hostPort) = await ConnectedAsync();
        var ct = TestContext.Current.CancellationToken;
        var buffer = new byte[8];
        for (byte i = 0; i < 32; i++)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var read = connection.ReadAsync(buffer, ct);
            var other = connection.ReadAsync(new byte[1], cancel.Token).AsTask();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
            guest.Send(hostPort, VsockHeader.OpRw, payload: [i]);
            Assert.Equal(1, await read);
            Assert.Equal(i, buffer[0]);
        }
        guest.Send(hostPort, VsockHeader.OpShutdown, VsockHeader.ShutdownSend);
        Assert.Equal(0, await connection.ReadAsync(buffer, ct));
    }

    [Fact]
    public async Task AForwardCanWaitWithoutConsumingDataOrGivingCredit()
    {
        var (guest, connection, port) = await ConnectedAsync(guestBuffer: 4096);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, await connection.ReadAsync(Memory<byte>.Empty, ct));
        var waiting = connection.WaitForDataAsync(ct);
        Assert.False(waiting.IsCompleted);
        guest.Send(port, VsockHeader.OpRw, bufAlloc: 4096, payload: new byte[3000]);
        Assert.Equal(3000, await waiting);
        Assert.Equal(3000, await connection.WaitForDataAsync(ct));
        Assert.Empty(guest.FromHost);

        var buffer = new byte[2048];
        Assert.Equal(2048, await connection.ReadAsync(buffer, ct));
        Assert.Equal(2048u, guest.Next().Header.FwdCnt);
        guest.Send(port, VsockHeader.OpShutdown, VsockHeader.ShutdownSend);
        Assert.Equal(952, await connection.WaitForDataAsync(ct));
        Assert.Equal(952, await connection.ReadAsync(buffer, ct));
        Assert.Equal(0, await connection.WaitForDataAsync(ct));
    }

    [Fact]
    public async Task AnIdleForwardWakesOnCancellationAndReset()
    {
        var (guest, connection, port) = await ConnectedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = connection.WaitForDataAsync(cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        waiting = connection.WaitForDataAsync(ct).AsTask();
        Assert.False(waiting.IsCompleted);
        guest.Send(port, VsockHeader.OpRst);
        var ex = await Assert.ThrowsAsync<VsockException>(() => waiting);
        Assert.Equal("ECONNRESET", ex.Code);
    }

    [Fact]
    public async Task PeerResetLeavesTheUnreadTailUntilItIsConsumed()
    {
        var (guest, connection, hostPort) = await ConnectedAsync();
        var ct = TestContext.Current.CancellationToken;
        var buffer = new byte[16];
        guest.Send(hostPort, VsockHeader.OpRw, payload: "onetwo"u8.ToArray());
        Assert.Equal(3, await connection.ReadAsync(buffer.AsMemory(0, 3), ct));
        guest.Send(hostPort, VsockHeader.OpRw, payload: "three"u8.ToArray());
        guest.Send(hostPort, VsockHeader.OpRst);
        Assert.Equal(8, await connection.ReadAsync(buffer, ct));
        Assert.Equal("twothree", Encoding.ASCII.GetString(buffer, 0, 8));
        var failed = connection.ReadAsync(buffer, ct); // the reset is the read's result: the call itself does not throw
        var ex = await Assert.ThrowsAsync<VsockException>(() => failed.AsTask());
        Assert.Equal("ECONNRESET", ex.Code);
    }

    [Fact]
    public async Task ReadingGivesTheGuestCredit()
    {
        var guest = new FakeGuest(bufferSize: 8192);
        var connecting = guest.Host.ConnectAsync(GuestPort, cancellationToken: TestContext.Current.CancellationToken);
        var (request, _) = guest.Next();
        guest.Send(request.SrcPort, VsockHeader.OpResponse);
        var connection = await connecting;
        guest.Send(request.SrcPort, VsockHeader.OpRw, payload: new byte[6000]);
        Assert.True(guest.Idle()); // nothing read yet: no credit update
        var buffer = new byte[8192];
        Assert.Equal(6000, await connection.ReadAsync(buffer, TestContext.Current.CancellationToken));
        var (update, _) = guest.Next();
        Assert.Equal(VsockHeader.OpCreditUpdate, update.Op);
        Assert.Equal(6000u, update.FwdCnt);
        Assert.Equal(8192u, update.BufAlloc);

        // Beyond the credit given is a protocol violation: reset
        guest.Send(request.SrcPort, VsockHeader.OpRw, payload: new byte[9000]);
        Assert.Equal(VsockCloseReason.Reset, await connection.Closed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(1, guest.Host.Statistics.Violations);
    }

    [Fact]
    public async Task ARefusedConnectThrows()
    {
        var guest = new FakeGuest();
        var connecting = guest.Host.ConnectAsync(GuestPort, cancellationToken: TestContext.Current.CancellationToken);
        var (request, _) = guest.Next();
        guest.Send(request.SrcPort, VsockHeader.OpRst);
        var ex = await Assert.ThrowsAsync<VsockException>(() => connecting);
        Assert.Equal("ECONNREFUSED", ex.Code);
        Assert.Equal(1, guest.Host.Statistics.Refused);
    }

    [Fact]
    public async Task ListenersAcceptGuestConnections()
    {
        var guest = new FakeGuest();
        using var listener = guest.Host.Listen(1020);
        Assert.Throws<VsockException>(() => guest.Host.Listen(1020));
        guest.Send(1020, VsockHeader.OpRequest);
        var (response, _) = guest.Next();
        Assert.Equal(VsockHeader.OpResponse, response.Op);
        var connection = await listener.AcceptAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(connection);
        Assert.Equal(GuestPort, connection.RemotePort);

        await connection.WriteAsync("hi"u8.ToArray(), TestContext.Current.CancellationToken);
        var (data, payload) = guest.Next();
        Assert.Equal(VsockHeader.OpRw, data.Op);
        Assert.Equal("hi", Encoding.ASCII.GetString(payload));

        // Nobody listens on 1021: RST
        guest.Send(1021, VsockHeader.OpRequest, guestPort: 5001);
        var (rst, _) = guest.Next();
        Assert.Equal(VsockHeader.OpRst, rst.Op);
    }

    [Fact]
    public async Task TheKernelExitingAbortsConnections()
    {
        var (guest, connection, _) = await ConnectedAsync();
        var read = connection.ReadAsync(new byte[16], TestContext.Current.CancellationToken).AsTask();
        guest.Host.Shutdown();
        var ex = await Assert.ThrowsAsync<VsockException>(() => read);
        Assert.Equal("ECONNABORTED", ex.Code);
        await Assert.ThrowsAsync<VsockException>(() => guest.Host.ConnectAsync(GuestPort, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ASnapshotKeepsAQuietConnectionAndARestoreTakesItOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var (guest, connection, hostPort) = await ConnectedAsync();
        guest.Send(hostPort, VsockHeader.OpRw, payload: "ping"u8.ToArray());
        // Data the reader has not handled, or not read: not quiet
        Assert.Equal("a request in flight", connection.SnapshotBlocker(0));
        var buffer = new byte[16];
        Assert.Equal(4, await connection.ReadAsync(buffer, ct));
        Assert.Equal("a request in flight", connection.SnapshotBlocker(0));
        Assert.Null(connection.SnapshotBlocker(4));
        await connection.WriteAsync("pong!"u8.ToArray(), ct);
        guest.Next();
        var saved = connection.SaveState();
        Assert.Equal((hostPort, GuestPort, 4u, 5u), (saved.LocalPort, saved.RemotePort, saved.RxCnt, saved.TxCnt));

        // Another host (the restored machine's) goes on with the counters where they were
        var restored = new FakeGuest();
        var adopted = restored.Host.Adopt(saved);
        Assert.Throws<VsockException>(() => restored.Host.Adopt(saved));
        restored.Send(hostPort, VsockHeader.OpRw, fwdCnt: 5, payload: "again"u8.ToArray());
        Assert.Equal(5, await adopted.ReadAsync(buffer, ct));
        Assert.Equal("again", Encoding.ASCII.GetString(buffer, 0, 5));
        await adopted.WriteAsync("ok"u8.ToArray(), ct);
        var (h, payload) = restored.Next();
        Assert.Equal(VsockHeader.OpRw, h.Op);
        Assert.Equal((hostPort, GuestPort), (h.SrcPort, h.DstPort));
        Assert.Equal(9u, h.FwdCnt); // the 4 bytes before the snapshot and the 5 after
        Assert.Equal("ok", Encoding.ASCII.GetString(payload));

        // A connection being shut down is not kept
        adopted.ShutdownSend();
        Assert.Equal("a shutdown on the way", adopted.SnapshotBlocker(9));
    }

    [Fact]
    public void VsockServicesBelongToOneMachineAndItsPrimaryCpu()
    {
        var left = new KernelHostServices();
        var right = new KernelHostServices();
        var first = new VsockDevice(true, irq => Assert.Equal(VsockDevice.Irq, irq));
        first.RegisterServices(left);
        new VsockDevice(false, _ => { }).RegisterServices(right);
        Assert.Null(left.For("rulidot_vsock", 1));
        Assert.Null(left.For("rulidot_net", 0));
        var a = left.For("rulidot_vsock", 0);
        var b = right.For("rulidot_vsock", 0);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Throws<MissingMethodException>(() => a("Close"));
        Assert.Equal(0, Assert.IsType<Func<int, int, int>>(a("Init"))(3, 8192));
        Assert.Equal(-19, Assert.IsType<Func<int, int, int>>(b("Init"))(3, 8192));
        first.Deliver([1, 2, 3]);
        first.Deliver([4, 5]);
        Assert.Equal(0, Assert.IsType<Func<int>>(b("RxLength"))());
        Assert.Equal(3, Assert.IsType<Func<int>>(a("RxLength"))());
        var receive = Assert.IsType<Func<Span<byte>, int>>(a("Receive"));
        Assert.Equal(3, receive([]));
        byte[] bytes = new byte[2];
        Assert.Equal(2, receive(bytes));
        Assert.Equal(new byte[] { 4, 5 }, bytes);
        Assert.Equal(1, first.PacketsToGuest);
        Assert.False(first.HasQueued);
    }

    [Fact]
    public void ARestoredKernelKeepsOnlyTheConnectionsTheHostTookOver()
    {
        var device = new VsockDevice(true, _ => { });
        Assert.Equal(0, device.Keep(1725, 564));
        device.KeepConnections([(1725u, 564u)]);
        Assert.Equal(1, device.Keep(1725, 564));
        Assert.Equal(0, device.Keep(1726, 564));
        Assert.False(device.HasQueued);
        device.Deliver([1, 2, 3]);
        Assert.True(device.HasQueued);
    }
}
