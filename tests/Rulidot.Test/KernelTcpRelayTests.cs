using System.Buffers.Binary;
using System.Threading.Channels;
using Rulidot.Devices;

namespace Rulidot.Test;

public class KernelTcpRelayTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Script the guest's end using real vsock packets. The host must never open a second connection
    // to retry a request whose TCP outcome is already known or uncertain.
    private sealed class Peer
    {
        private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
        private uint _hostPort;

        public Peer()
        {
            Host = new VsockHost(p => _packets.Writer.TryWrite(p), _ => { });
            Host.DeviceReady(3, 65536);
        }

        public VsockHost Host { get; }

        /// <summary>The host's end of the connection that <see cref="Send"/> writes to: the last one heard from.</summary>
        public uint HostPort { get => _hostPort; set => _hostPort = value; }

        public bool Idle => !_packets.Reader.TryPeek(out _);

        public void Send(ushort op, params byte[] payload)
            => Host.Receive(new VsockHeader(3, 2, 1017, _hostPort, 0, VsockHeader.TypeStream, op, 0, 65536, 0).Encode(payload));

        private async Task<byte[]> Next(ushort op)
        {
            byte[] packet = await _packets.Reader.ReadAsync(Token).AsTask().WaitAsync(Timeout, Token);
            var header = VsockHeader.Read(packet);
            Assert.Equal(op, header.Op);
            Assert.Equal(1017u, header.DstPort);
            _hostPort = header.SrcPort;
            return packet[VsockHeader.Size..];
        }

        public async Task<uint> AcceptAsync(uint port = 6379)
        {
            await Next(VsockHeader.OpRequest);
            Send(VsockHeader.OpResponse);
            byte[] request = await Next(VsockHeader.OpRw);
            Assert.Equal(8, request.Length);
            Assert.Equal("RLT1"u8.ToArray(), request[..4]);
            Assert.Equal(port, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(4)));
            return _hostPort;
        }

        public async Task ResetAsync()
        {
            await Next(VsockHeader.OpRst);
            Assert.Equal(0, Host.Statistics.Open);
            Assert.False(_packets.Reader.TryPeek(out _));
        }
    }

    [Fact]
    public async Task AForwardSeesTheBytesAlreadyReadByKwtty()
    {
        var peer = new Peer();
        var connection = new VsockConnection(peer.Host, 5000, Kwtty.Port, VsockConnection.ConnState.Established);
        await using var socket = new GuestSocket(connection, [7, 8, 9]);
        Assert.Equal(3, await socket.WaitForDataAsync(Token));
        var data = new byte[2];
        Assert.Equal(2, await socket.ReadAsync(data, Token));
        Assert.Equal(new byte[] { 7, 8 }, data);
        Assert.Equal(1, await socket.WaitForDataAsync(Token));
        Assert.Equal(1, await socket.ReadAsync(data, Token));
        Assert.Equal(9, data[0]);
        connection.Reset();
    }

    [Fact]
    public async Task AReplyMayBeSplitAndEndWithServerData()
    {
        var peer = new Peer();
        var connecting = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, Token);
        await peer.AcceptAsync();
        peer.Send(VsockHeader.OpRw, 0);
        peer.Send(VsockHeader.OpRw, 0, 0, 0, 7, 8, 9);
        await using var socket = await connecting;
        var data = new byte[3];
        await socket.ReadExactlyAsync(data, Token);
        Assert.Equal(new byte[] { 7, 8, 9 }, data);
        peer.Send(VsockHeader.OpRst);
    }

    [Fact]
    public async Task AConnectToAPortWaitsForTheReplyToTheOneBeforeIt()
    {
        var peer = new Peer();
        var first = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, Token);
        uint firstPort = await peer.AcceptAsync();
        var second = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, Token);
        var other = KernelTcpRelay.ConnectAsync(peer.Host, 6380, Timeout, Token);
        // Another port goes ahead. Had the second request been sent, it would be the one read here.
        await peer.AcceptAsync(6380);
        peer.Send(VsockHeader.OpRw, 0, 0, 0, 0);
        await using var otherSocket = await other;
        Assert.False(second.IsCompleted);
        Assert.True(peer.Idle);

        peer.HostPort = firstPort;
        peer.Send(VsockHeader.OpRw, 0, 0, 0, 0);
        await using var firstSocket = await first;
        await peer.AcceptAsync();
        peer.Send(VsockHeader.OpRw, 0, 0, 0, 0);
        await using var secondSocket = await second;
    }

    [Theory]
    [InlineData(111u, "ECONNREFUSED")]
    [InlineData(110u, "ETIMEDOUT")]
    [InlineData(99u, "EADDRNOTAVAIL")]
    [InlineData(uint.MaxValue, "EPROTO")]
    public async Task AnErrorEndsTheRequest(uint errno, string code)
    {
        var peer = new Peer();
        var connecting = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, Token);
        await peer.AcceptAsync();
        byte[] reply = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(reply, errno);
        peer.Send(VsockHeader.OpRw, reply);
        var ex = await Assert.ThrowsAsync<GuestProcessException>(() => connecting);
        Assert.Equal(code, ex.Code);
        await peer.ResetAsync();
    }

    [Fact]
    public async Task ResetBeforeTheReplyFailsTheConnect()
    {
        var peer = new Peer();
        var connecting = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, Token);
        await peer.AcceptAsync();
        peer.Send(VsockHeader.OpRw, 0, 0);
        peer.Send(VsockHeader.OpRst);
        var ex = await Assert.ThrowsAsync<GuestProcessException>(() => connecting);
        Assert.Equal("ECONNRESET", ex.Code);
        Assert.Equal(0, peer.Host.Statistics.Open);
    }

    [Fact]
    public async Task CancellationWhileWaitingForTheReplyResetsTheConnection()
    {
        var peer = new Peer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var connecting = KernelTcpRelay.ConnectAsync(peer.Host, 6379, Timeout, cts.Token);
        await peer.AcceptAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        await peer.ResetAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ForwardedStreamsCanHalfCloseUnderBackpressure(int cpus)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, EnableKernelTcpRelay = true });
        Assert.SkipUnless(machine.KernelTcpRelayEnabled, "This kernel predates the vsock TCP relay");
        await machine.StartAsync(Token);
        // A listening BusyBox nc starts cat for each connection. There is no network device.
        var server = await machine.ExecuteAsync("sh",
            ["-c", "(nc -ll -p 7777 -e /bin/cat </dev/null >/dev/null 2>&1 &); sleep 1"], cancellationToken: Token);
        Assert.Equal(0, server.ExitCode);

        // A refusal has only the eight-byte relay request, even if the guest rejects the target port.
        var vsock = machine.Vsock!;
        long before = vsock.Statistics.BytesOut;
        var refused = await Assert.ThrowsAsync<GuestProcessException>(() => machine.ConnectGuestAsync(7778, cancellationToken: Token));
        Assert.Equal("ECONNREFUSED", refused.Code);
        Assert.Equal(8, vsock.Statistics.BytesOut - before);

        using var forward = machine.ForwardPort(0, 7777);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await Task.WhenAll(EchoAsync(1), EchoAsync(2));

        async Task EchoAsync(int seed)
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(forward.LocalEndPoint.Address, forward.LocalEndPoint.Port, ct);
            var stream = client.GetStream();
            // Larger than the relay's buffer and the vsock credit. Read the echo only after sending.
            byte[] data = new byte[vsock.BufferSize + 1];
            new Random(seed).NextBytes(data);
            await stream.WriteAsync(data, ct);
            client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, ct);
            Assert.Equal(data, received.ToArray());
        }
    }
}
