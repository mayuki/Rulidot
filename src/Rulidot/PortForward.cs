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
        // Keep the two buffers small on idle connections. A read may span several vsock packets.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var ct = stop.Token;
            int n;
            while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            shutdown();
        }
        catch (Exception)
        {
            // A reset must also release the opposite pump, which may be waiting on an idle socket.
            stop.Cancel();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>Stops listening and drops the forwarded connections.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
