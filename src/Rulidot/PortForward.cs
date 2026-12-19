using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace Rulidot;

/// <summary>
/// Forwards TCP connections from a host port to a port on the guest's 127.0.0.1 (<see cref="LinuxMachine.ForwardPort"/>),
/// over vsock. Half-closes pass through in both directions.
/// </summary>
public sealed class PortForward : IDisposable
{
    private readonly LinuxMachine _machine;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _log;

    internal PortForward(LinuxMachine machine, IPEndPoint endpoint, int guestPort, Action<string>? log)
    {
        _machine = machine;
        GuestPort = guestPort;
        _log = log;
        _listener = new TcpListener(endpoint);
        _listener.Start();
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _ = AcceptLoopAsync();
    }

    /// <summary>Where the host listens.</summary>
    public IPEndPoint LocalEndPoint { get; }

    public int GuestPort { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = ForwardAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            GuestSocket guest;
            try
            {
                guest = await _machine.ConnectGuestAsync(GuestPort, cancellationToken: _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] forward to guest port {GuestPort}: {ex.Message}");
                return;
            }
            await using (guest.ConfigureAwait(false))
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                var network = client.GetStream();
                await Task.WhenAll(CopyAsync(network, guest, guest.ShutdownSend, stop),
                    CopyAsync(guest, network, () => client.Client.Shutdown(SocketShutdown.Send), stop)).ConfigureAwait(false);
            }
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, Action shutdown, CancellationTokenSource stop)
    {
        const int bufferSize = 16 * 1024;
        var ct = stop.Token;
        try
        {
            while (true)
            {
                int size = bufferSize;
                if (from is GuestSocket guest)
                {
                    size = Math.Min(bufferSize, await guest.WaitForDataAsync(ct).ConfigureAwait(false));
                    if (size == 0) break;
                }
                else
                {
                    // A zero-byte NetworkStream read waits for readability. Only the next read can tell EOF.
                    await from.ReadAsync(Memory<byte>.Empty, ct).ConfigureAwait(false);
                }

                byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
                int n = buffer.Length; // Clear the whole buffer if the read throws.
                try
                {
                    n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                finally
                {
                    buffer.AsSpan(0, n).Clear();
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            shutdown();
        }
        catch (Exception)
        {
            // A reset must also release the opposite pump, which may be waiting on an idle socket.
            stop.Cancel();
        }
    }

    /// <summary>Stops listening and drops the forwarded connections.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
