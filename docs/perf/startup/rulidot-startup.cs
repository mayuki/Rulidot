// In-process start-up of Rulidot: four machines one after another (LinuxMachine.Create, StartAsync, the first
// ExecuteAsync("true"), then 20 more), a snapshot of the fourth, and three restores of it.
//
//   dotnet run docs/perf/startup/rulidot-startup.cs -c Release -- --precompile      (the single-file configuration)
//   RULIDOT_CPU_BACKEND=none|il dotnet run ... -- --precompile             (interpreter, IL)
//
// For the Native AOT configuration the same Program was published as a Native AOT project that imports
// eng/LinkedKernel.targets (see README.md, Measuring), without --precompile. PublishAot=false is needed here: a
// file-based app is Native AOT by default, and a process that is cannot load or compile a kernel.
#:project ../../../src/Rulidot
#:property PublishAot=false
#:property TieredPGO=false
using System.Diagnostics;
using Rulidot;
using Rulidot.Host;

string Kernel = Path.GetFullPath(Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? ".", "../../../kernel/unkernel.wasm"));
bool pre = args.Contains("--precompile");
var total = Stopwatch.StartNew();
for (int m = 0; m < 4; m++)
{
    var sw = Stopwatch.StartNew();
    await using var machine = LinuxMachine.Create(new LinuxMachineOptions
    {
        KernelPath = Kernel, Precompile = pre, MemoryMiB = 256,
    });
    await machine.StartAsync();
    var started = sw.Elapsed.TotalMilliseconds;
    var r = await machine.ExecuteAsync("true", []);
    var first = sw.Elapsed.TotalMilliseconds;
    var lat = new List<double>();
    for (int i = 0; i < 20; i++) { var s = Stopwatch.StartNew(); await machine.ExecuteAsync("true", []); lat.Add(s.Elapsed.TotalMilliseconds); }
    lat.Sort();
    Console.WriteLine($"machine {m + 1}: StartAsync {started:F0} ms, first exec result {first:F0} ms, exec median {lat[10]:F1} ms (min {lat[0]:F1}), ws {Environment.WorkingSet / 1048576} MiB");
}
{
    var snapMachine = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = Kernel, Precompile = pre });
    await snapMachine.StartAsync();
    await snapMachine.ExecuteAsync("true", []);
    var sw = Stopwatch.StartNew();
    var snap = await snapMachine.SnapshotAsync(new SnapshotOptions { Stop = true });
    Console.WriteLine($"snapshot {sw.Elapsed.TotalMilliseconds:F0} ms");
    await snapMachine.DisposeAsync();
    for (int k = 0; k < 3; k++)
    {
        sw.Restart();
        await using var restored = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = Kernel, Precompile = pre, Restore = snap });
        await restored.StartAsync();
        var a = sw.Elapsed.TotalMilliseconds;
        await restored.ExecuteAsync("true", []);
        Console.WriteLine($"restore {k + 1}: StartAsync {a:F0} ms, first exec result {sw.Elapsed.TotalMilliseconds:F0} ms");
    }
}
