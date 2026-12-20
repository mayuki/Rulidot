using System.Net;
using System.Net.Sockets;

namespace Rulidot;

/// <summary>
/// Forwards TCP connections via the guest's kwtty TCP proxy (<see cref="LinuxMachine.ForwardPort"/>)
/// or directly to a vsock service (<see cref="LinuxMachine.ForwardVsock"/>).
/// Half-closes pass through in both directions.
/// </summary>
public sealed class PortForward : IDisposable
{
    private readonly Func<CancellationToken, Task<GuestSocket>> _connect;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _log;

    internal PortForward(IPEndPoint endpoint, int guestPort, Func<CancellationToken, Task<GuestSocket>> connect, Action<string>? log)
    {
        _connect = connect;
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
            NetworkStream stream;
            GuestSocket guest;
            try
            {
                client.NoDelay = true;
                stream = client.GetStream();
                guest = await _connect(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    _log?.Invoke($"[host] forward to guest port {GuestPort}: {ex.Message}");
                return;
            }
            await using (guest.ConfigureAwait(false))
            using (var connection = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                async Task CopyAsync(Stream from, Stream to, Action shutdown)
                {
                    try
                    {
                        await from.CopyToAsync(to, 64 * 1024, connection.Token).ConfigureAwait(false);
                        shutdown();
                    }
                    catch (Exception)
                    {
                        // A reset must also wake the other direction's pending
                        // read. A clean half-close leaves that direction open.
                        connection.Cancel();
                    }
                }
                await Task.WhenAll(CopyAsync(stream, guest, guest.ShutdownSend),
                    CopyAsync(guest, stream, () => client.Client.Shutdown(SocketShutdown.Send))).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Stops listening and drops the forwarded connections.</summary>
    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
