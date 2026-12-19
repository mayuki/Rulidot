// In-process start-up of cs-linux, the same steps as rulidot-startup.cs: Machine with MachineConfig.Jit, RunAsync,
// ExecAsync("true") x 21, SnapshotAsync of the fourth machine, Machine.Restore x 3.
//
//   dotnet run cslinux-startup.cs -c Release -- none|region|block
//
// Edit the #:project line to point at a cs-linux checkout first (it was run against cs-linux 51e6196, with its
// LinuxWasm2Cs package from nuget.org; NUGET_PACKAGES set to a directory of its own).
#:project <path to a cs-linux checkout>/src/CsLinux.Core
#:property PublishAot=false
using System.Diagnostics;
using CsLinux;

var jit = args.Length > 0 && args[0] == "block" ? GuestJit.BasicBlock : args.Length > 0 && args[0] == "region" ? GuestJit.Region : GuestJit.None;
Machine? last = null;
for (int m = 1; m <= 4; m++)
{
    var sw = Stopwatch.StartNew();
    var vm = new Machine(new MachineConfig { Jit = jit });
    _ = vm.RunAsync();
    await vm.ExecAsync("true");
    var first = sw.Elapsed.TotalMilliseconds;
    var lat = new List<double>();
    for (int i = 0; i < 20; i++) { var s = Stopwatch.StartNew(); await vm.ExecAsync("true"); lat.Add(s.Elapsed.TotalMilliseconds); }
    lat.Sort();
    Console.WriteLine($"machine {m}: first exec result {first:F0} ms, exec median {lat[10]:F1} ms (min {lat[0]:F1}), ws {Environment.WorkingSet / 1048576} MiB");
    if (m < 4) vm.Dispose(); else last = vm;
}
var t = Stopwatch.StartNew();
var snap = await last!.SnapshotAsync();
Console.WriteLine($"snapshot {t.Elapsed.TotalMilliseconds:F0} ms");
last.Dispose();
for (int k = 1; k <= 3; k++)
{
    t.Restart();
    var r = Machine.Restore(snap, new MachineConfig { Jit = jit });
    _ = r.RunAsync();
    await r.ExecAsync("true");
    Console.WriteLine($"restore {k}: first exec result {t.Elapsed.TotalMilliseconds:F1} ms");
    r.Dispose();
}
