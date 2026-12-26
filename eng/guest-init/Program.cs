using System.Diagnostics;
using System.Globalization;
using Rulidot;
using Rulidot.Networking;

// Each invocation boots a fresh machine. Use the same linked kernel and read every
// variant (including the original initramfs) before starting the stopwatch.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2 || !int.TryParse(args[1], out int cpus) || cpus < 1)
    throw new ArgumentException("GuestInitBench INITRD CPUS");
string? Option(string key) => Environment.GetEnvironmentVariable("INITBENCH_" + key);
using var network = Option("OFFLINE") == "1" ? null : new NetStack();
var options = new LinuxMachineOptions
{
    Initrd = File.ReadAllBytes(args[0]),
    Network = network, MemoryMiB = 192, Cpus = cpus,
    UseKernelAssembly = true, KernelPath = "kernel/unkernel.wasm",
    DistroImage = Option("DISTRO"), DataDiskPath = Option("DATA"),
    ExtraCommandLine = Option("APPEND"),
};
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
long start = Stopwatch.GetTimestamp();
await using var machine = LinuxMachine.Create(options);
try
{
    await machine.StartAsync(token);
    var first = await machine.ExecuteAsync("true", cancellationToken: token);
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (first.ExitCode != 0 || machine.CpusStarted != cpus || !machine.GuestCpuIsOfTheKernelsAssembly)
        throw new InvalidOperationException("Unexpected exit, CPU count or kernel loading mode");
    var stats = machine.GuestCpuCounters!;
    Console.WriteLine($"{ms:F4},{stats["instructions"]},{stats["blocks"]},{stats["translateMilliseconds"]}");
    var count = await machine.ExecuteAsync("nproc", cancellationToken: token);
    if (count.ExitCode != 0 || count.StandardOutput.Trim() != cpus.ToString())
        throw new InvalidOperationException($"Unexpected nproc result {count.StandardOutput}");
    if (Option("CHECK") is string check)
    {
        var result = await machine.ExecuteAsync("sh", ["-c", check], cancellationToken: token);
        Console.Write(result.StandardOutput);
        Console.Error.Write(result.StandardError);
        if (result.ExitCode != 0) throw new InvalidOperationException($"Check exited with {result.ExitCode}");
        Console.Error.Write(machine.ConsoleText);
    }
}
catch
{
    Console.Error.Write(machine.ConsoleText);
    throw;
}
