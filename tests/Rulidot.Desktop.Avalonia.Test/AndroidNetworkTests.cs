using System.Net;
using System.Net.Sockets;
using System.Text;
using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public partial class AndroidLiveTests
{
    // Chain the two real ADB mappings. Both legs must pass traffic even
    // on an offline guest. Only remove the ephemeral mappings we created.
    private static async Task CheckAdbTunnels(Func<string[], Task<string>> device, string apk, CancellationToken token)
    {
        var policy = AndroidSession.NetworkOptions(Environment.GetEnvironmentVariable("RULIDOT_ANDROID_HOST_LOOPBACK"));
        // For a scoped live test, reserve one of the explicitly requested
        // ports ourselves. Never send a test request to an existing service.
        using var server = new TcpListener(IPAddress.Loopback, policy.HostLoopbackPorts?.First() ?? 0);
        server.Start();
        int target = ((IPEndPoint)server.LocalEndpoint).Port;
        int guest = int.Parse(await device(["reverse", "tcp:0", $"tcp:{target}"]));
        try
        {
            int local = int.Parse(await device(["forward", "tcp:0", $"tcp:{guest}"]));
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, local, deadline.Token);
                byte[] request = Guid.NewGuid().ToByteArray();
                await client.GetStream().WriteAsync(request, deadline.Token);
                using var peer = await server.AcceptTcpClientAsync(deadline.Token);
                byte[] buffer = new byte[request.Length];
                await peer.GetStream().ReadExactlyAsync(buffer, deadline.Token);
                Assert.Equal(request, buffer);
                byte[] response = Guid.NewGuid().ToByteArray();
                await peer.GetStream().WriteAsync(response, deadline.Token);
                await client.GetStream().ReadExactlyAsync(buffer, deadline.Token);
                Assert.Equal(response, buffer);
                Console.WriteLine($"ADB forward and reverse passed via guest TCP port {guest}");
            }
            finally { await device(["forward", "--remove", $"tcp:{local}"]); }
            Assert.Contains("Success", await device(["install", "-r", apk]));
            await CheckNetworkApp(device, server, guest, policy.HostLoopback, token);
        }
        finally { await device(["reverse", "--remove", $"tcp:{guest}"]); }
    }

    private static async Task CheckNetworkApp(Func<string[], Task<string>> device, TcpListener server, int guest,
        bool allow, CancellationToken token)
    {
        var nonce = Guid.NewGuid().ToString("N");
        List<string> args = ["shell", "am", "instrument", "-w", "-e", "nonce", nonce, "-e", "reverse", guest.ToString()];
        bool network = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_NETWORK") == "1";
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        if (network)
            args.AddRange(["-e", "direct", port.ToString(), "-e", "allow", allow ? "yes" : "no"]);
        args.Add("org.rulidot.devnet/.NetworkTest");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var udp = allow ? new UdpClient(new IPEndPoint(IPAddress.Loopback, port)) : null;
        async Task Respond()
        {
            for (int i = 0; i < (allow ? 2 : 1); i++)
            {
                using var client = await server.AcceptTcpClientAsync(deadline.Token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                Assert.Equal($"GET /{nonce} HTTP/1.1", await reader.ReadLineAsync(deadline.Token));
                while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
                string body = "http-" + nonce;
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), deadline.Token);
            }
            if (udp == null) return;
            var datagram = await udp.ReceiveAsync(deadline.Token);
            Assert.Equal(nonce, Encoding.ASCII.GetString(datagram.Buffer));
            await udp.SendAsync(Encoding.ASCII.GetBytes("udp-" + nonce), datagram.RemoteEndPoint, deadline.Token);
        }
        var responses = Respond();
        try
        {
            var result = await device(args.ToArray());
            Assert.True(result.Contains("INSTRUMENTATION_CODE: -1"), result);
            await responses;
            Assert.False(server.Pending());
            Console.WriteLine("Network verified from APK via adb reverse, gateway " +
                (allow ? $"HTTP and UDP on {port}" : network ? "blocked" : "offline"));
        }
        finally { await deadline.CancelAsync(); }
    }
}
