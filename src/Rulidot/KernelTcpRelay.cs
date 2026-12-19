using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Rulidot.Devices;

namespace Rulidot;

/// <summary>
/// One vsock connection per TCP stream. The guest kernel takes "RLT1" and the port as a little-endian u32,
/// then replies with one little-endian u32 (zero or a positive Linux errno). All following bytes are TCP data.
/// </summary>
internal static class KernelTcpRelay
{
    internal const uint Port = 1017;

    // The connect requests to one guest port that are waiting for their reply, one at a time (see ConnectAsync).
    private static readonly ConditionalWeakTable<VsockHost, ConcurrentDictionary<int, SemaphoreSlim>> s_connecting = [];

    public static async Task<GuestSocket> ConnectAsync(VsockHost vsock, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var ct = cts.Token;
        VsockConnection? connection = null;
        // The guest kernel connects at once, unlike a guest process started per connection. Requests that arrive
        // together would put their SYNs into the loopback queue together, and a listener of a small backlog drops all
        // but the first (no SYN-ACK of the first is handled before the rest arrive). Their retransmits, after the same
        // backoff, collide again. One connect to a port at a time instead finishes its handshake before the next SYN.
        var gate = s_connecting.GetOrCreateValue(vsock).GetOrAdd(port, _ => new SemaphoreSlim(1, 1));
        bool entered = false;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            connection = await vsock.ConnectAsync(Port, timeout, ct).ConfigureAwait(false);
            byte[] request = new byte[8];
            "RLT1"u8.CopyTo(request);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4), (uint)port);
            await connection.WriteAsync(request, ct).ConfigureAwait(false);

            // Read exactly the status. A server greeting may already be in the very same vsock packet.
            var reply = request.AsMemory(0, 4);
            while (!reply.IsEmpty)
            {
                int n = await connection.ReadAsync(reply, ct).ConfigureAwait(false);
                if (n == 0) throw new GuestProcessException("ECONNRESET", "TCP relay closed before the connect reply");
                reply = reply[n..];
            }
            uint error = BinaryPrimitives.ReadUInt32LittleEndian(request);
            if (error > 4095) throw new GuestProcessException("EPROTO", $"TCP relay sent invalid errno {error}");
            if (error != 0)
            {
                // Include the connect errors that kwtty names but LinuxErrno does not.
                string code = error switch
                {
                    97 => "EAFNOSUPPORT",
                    99 => "EADDRNOTAVAIL",
                    101 => "ENETUNREACH",
                    _ => Enum.GetName((LinuxErrno)error) ?? "EOTHER",
                };
                throw new GuestProcessException(code, $"{code}: connect to 127.0.0.1:{port} (errno {error})");
            }
            return new GuestSocket(connection, []);
        }
        catch (Exception ex)
        {
            connection?.Reset();
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new GuestProcessException("ETIMEDOUT", "TCP relay did not answer in time", ex);
            if (ex is VsockException v)
                throw new GuestProcessException(v.Code == "ECONNREFUSED" ? "EREMOTE" : v.Code, $"TCP relay: {v.Message}", v);
            throw;
        }
        finally
        {
            if (entered) gate.Release();
        }
    }
}
