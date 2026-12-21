using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Rulidot;
using Rulidot.Networking;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3)
    throw new ArgumentException("NetworkBench CPUS TRIALS CLIENT");
int cpus = int.Parse(args[0]), repeats = int.Parse(args[1]);
const int rx = 32 * 1048576, tx = 96 * 1048576;
byte[] client = File.ReadAllBytes(args[2]);
using var backend = new Peer(tx);
using var network = new NetStack(new NetStackOptions { Backend = backend });
var start = Stopwatch.GetTimestamp();
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    Network = network, Cpus = cpus, MemoryMiB = 192,
    UseKernelAssembly = true, KernelPath = "kernel/unkernel.wasm",
});
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
await machine.StartAsync(timeout.Token);
var ready = await machine.ExecuteAsync("true", cancellationToken: timeout.Token);
double boot = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
if (ready.ExitCode != 0 || machine.CpusStarted != cpus || !machine.GuestCpuIsOfTheKernelsAssembly)
    throw new Exception("Unexpected CPU count or kernel loading mode");
Console.WriteLine($"boot,0,{boot:F4},0,0,0");
if (repeats == 0) return;
var setup = await machine.ExecuteAsync("sh", ["-c", "cat >/tmp/client && chmod 755 /tmp/client"],
    new GuestProcessOptions { StandardInput = client }, timeout.Token);
if (setup.ExitCode != 0) throw new Exception(setup.StandardError);

async Task Run(string op, int bytes, int trial)
{
    var peer = backend.Prepare(op, bytes, timeout.Token);
    long allocated = GC.GetTotalAllocatedBytes();
    double cpu = ProcessClock.Milliseconds();
    long t = Stopwatch.GetTimestamp();
    var result = await machine.ExecuteAsync("/tmp/client", [op, bytes.ToString()], cancellationToken: timeout.Token);
    if (result.ExitCode == 0) await peer;
    var elapsed = Stopwatch.GetElapsedTime(t);
    cpu = ProcessClock.Milliseconds() - cpu;
    allocated = GC.GetTotalAllocatedBytes() - allocated;
    if (result.ExitCode != 0 || !backend.Complete)
        throw new Exception($"{op}: exit {result.ExitCode}, {result.StandardError}, wrote {backend.Written} bytes");
    if (trial > 0)
        Console.WriteLine($"{op},{trial},{elapsed.TotalMilliseconds:F4},{bytes / 1048576.0 / elapsed.TotalSeconds:F3},{cpu:F4},{allocated}");
}

// Check the byte pattern in both directions outside the timed trials.
await Run("check", 262157, -1);
await Run("tx", 262157, -1);
for (int i = 0; i <= repeats; i++)
{
    await Run("rx", rx, i);
    await Run("tx", tx, i);
}

// Linux x64/arm64. Wall time includes descheduling, the process CPU clock does not.
static class ProcessClock
{
    [DllImport("libc")]
    private static extern int clock_gettime(int id, out Timespec ts);
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Seconds, Nanoseconds; }
    public static double Milliseconds() => clock_gettime(2, out var ts) == 0
        ? ts.Seconds * 1000.0 + ts.Nanoseconds / 1e6
        : throw new InvalidOperationException("CLOCK_PROCESS_CPUTIME_ID unavailable");
}

// Send the guest's test connection through the regular socket backend to a local peer.
sealed class Peer : INetworkBackend
{
    private readonly byte[] _data;
    private int _in, _out;
    public int Written { get; private set; }
    public bool Complete => Written == _out;

    private readonly SocketNetworkBackend _sockets;
    private readonly TcpListener _listener;
    private readonly byte[] _buffer = new byte[65536];

    public Peer(int capacity)
    {
        _sockets = new SocketNetworkBackend();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _data = new byte[capacity];
        for (int i = 0; i < capacity; i++) _data[i] = (byte)(i ^ (i >> 8));
    }

    public Task Prepare(string op, int bytes, CancellationToken token)
    {
        _in = op == "tx" ? 0 : bytes;
        _out = bytes - _in;
        Written = 0;
        return ServeAsync(_listener, token);
    }

    private async Task ServeAsync(TcpListener listener, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        if (_in > 0)
            await stream.WriteAsync(_data.AsMemory(0, _in), token);
        else
        {
            int n;
            while ((n = await stream.ReadAsync(_buffer, token)) != 0)
                Verify(_buffer.AsSpan(0, n));
        }
        client.Client.Shutdown(SocketShutdown.Send);
    }

    private void Verify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > _out - Written || !bytes.SequenceEqual(_data.AsSpan(Written, bytes.Length)))
            throw new Exception("TX corruption");
        Written += bytes.Length;
    }

    public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
    {
        if (host != "198.51.100.1" || port != 8080) throw new Exception("Unexpected connection");
        return _sockets.Connect("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, events);
    }

    public void Dispose()
    {
        _sockets.Dispose();
        _listener.Stop();
    }

    public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events) => null;
    public Task<IPAddress[]> LookupAsync(string name, CancellationToken token = default) => throw new NotSupportedException();
}
