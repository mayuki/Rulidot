using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace Rulidot.Desktop.Avalonia.Test;

public partial class AndroidLiveTests
{
    // SurfaceFlinger's driver can differ from the browser's. With --adb,
    // ask Chromium itself and exercise its actual MSAA resolve path.
    private static async Task CheckChromiumGpu(string address, bool virgl, CancellationToken token)
    {
        await Adb(token, "connect", address);
        try
        {
            int port = int.Parse(await Adb(token, "-s", address, "forward", "tcp:0", "localabstract:chrome_devtools_remote"));
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                await CheckDevTools(port, virgl, limit.Token);
            }
            finally { await Adb(token, "-s", address, "forward", "--remove", $"tcp:{port}"); }
        }
        finally { await Adb(token, "disconnect", address); }
    }

    private static async Task CheckDevTools(int port, bool virgl, CancellationToken token)
    {
        // Only connect to the temporary local port. Do not follow URLs supplied by the guest.
        async Task<JsonElement> Call(string path, object request)
        {
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/devtools/{path}"), token);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request).AsMemory(), WebSocketMessageType.Text, true, token);
            byte[] buffer = new byte[128 * 1024];
            int size = 0;
            while (true)
            {
                Assert.True(size < buffer.Length);
                var frame = await socket.ReceiveAsync(buffer.AsMemory(size), token);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                size += frame.Count;
                if (frame.EndOfMessage) break;
            }
            var response = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, size));
            Assert.Equal(1, response.GetProperty("id").GetInt32());
            return response.GetProperty("result");
        }

        var info = await Call("browser", new { id = 1, method = "SystemInfo.getInfo" });
        var gpu = info.GetProperty("gpu");
        var renderer = gpu.GetProperty("auxAttributes").GetProperty("glRenderer").GetString();
        var status = gpu.GetProperty("featureStatus");
        Console.WriteLine($"Chromium GL: {renderer}, rasterization={status.GetProperty("rasterization")}");
        Assert.Contains(virgl ? "virgl" : "SwiftShader", renderer);
        Assert.Equal("enabled", status.GetProperty("gpu_compositing").GetString());
        Assert.Equal(virgl ? "enabled" : "disabled_software", status.GetProperty("rasterization").GetString());

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var pages = await http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{port}/json/list", token);
        var page = pages.EnumerateArray().First(p => p.GetProperty("type").GetString() == "page" &&
            p.GetProperty("url").GetString() == "https://www.iana.org/help/example-domains");
        string id = page.GetProperty("id").GetString()!;
        Assert.Matches("^[0-9a-fA-F]+$", id);
        const string expression = """
            (() => {
              const gl = document.createElement("canvas").getContext("webgl2", {antialias: true});
              const pixel = new Uint8Array(4);
              gl.clearColor(0.2, 0.4, 0.8, 1);
              gl.clear(gl.COLOR_BUFFER_BIT);
              gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
              return [...pixel, gl.getError(), gl.getParameter(gl.SAMPLES)];
            })()
            """;
        var result = await Call($"page/{id}", new { id = 1, method = "Runtime.evaluate", @params = new { expression, returnByValue = true } });
        var values = result.GetProperty("result").GetProperty("value").Deserialize<int[]>();
        Assert.Equal(new[] { 51, 102, 204, 255, 0, 4 }, values);
    }
}
