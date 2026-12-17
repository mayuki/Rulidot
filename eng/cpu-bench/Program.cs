using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Running;

// cpu-bench: micro-benchmarks of the guest CPU engine's own work (README.md), with BenchmarkDotNet's arguments:
// --filter '*', --filter '*MakeBlocks*', --job short, ... The engine makes x64 code on Linux and Windows, and arm64
// code on those and macOS: elsewhere the benchmarks that make blocks have none to make.
var config = DefaultConfig.Instance.AddDiagnoser(MemoryDiagnoser.Default);
BenchmarkSwitcher.FromAssembly(typeof(CpuBench.GuestCode).Assembly).Run(args, config);
