#:property PublishAot=false
#:property TieredPGO=false
// The profile that the Native AOT executables are compiled with (the CLIs with -p:RulidotAot=true, as a release
// builds them: eng/LinkedKernel.targets, which eng/RulidotTool.targets imports for them; docs/architecture.md,
// Start-up: The profile of the linked kernel): what code of the kernel, its CPU engine and the host ran how often,
// and which way its branches went, written for the compiler as eng/aot-pgo.mibc.
//
//   dotnet run --file eng/aot-pgo.cs -c Release [-- --out FILE] [--work DIR] [--dotnet-pgo PATH] [--only NAME,...]
//
// eng/update-kernel runs it once it has saved the kernel's assemblies, since the profile is of the code it was
// counted on; run it alone when the host's code has changed much.
//
// A Native AOT executable has no JIT to compile its code again by what it does: the runtime's tiers, with their
// profile (dynamic PGO), are not there, and the compiler knows of a method only its IL. So the same IL runs first
// where there is a JIT: the build that the publish compiles (dotnet build src/Rulidot.Cli -r RID --self-contained
// -p:RulidotAot=true: the application's assemblies, the kernel's saved assemblies as references, the runtime of the
// same version as the compiler's, and the same switches, the kernel linked in as it is in the executable), whose JIT
// counts as the tiers do. What it counted goes to an EventPipe trace (DOTNET_EnableEventPipe, the runtime's JIT events and
// its instrumentation's data), and dotnet-pgo, the runtime's tool for that, makes the profile of it.
//
// The kernel's saved assemblies ask the JIT to optimize some of their methods at once (AggressiveOptimization:
// the split functions and their parts, the engine's loops), which the tiers then neither instrument nor count.
// The copies that this run uses have the flag taken off (as KernelPrecompiler does for crossgen2), so that they
// go through the tiers like the rest: their IL and metadata tokens are the same, and so is the profile's view of
// them. The forms of the engine's interpreter keep it (JitOnly): they are a jump from one to the next only where
// they are optimized, which the engine asks of them before it runs them as such; they are straight code, which
// counts tell little about.
//
// dotnet-pgo is not on nuget.org. It is installed (once, under --work) from the .NET team's public feed of the
// runtime's version (dotnet<major>-transport), of the same version as the runtime that the training ran on;
// --dotnet-pgo names one that is there already.
//
// Each workload is a run of the executable in the base shell (no distro image: nothing is downloaded), with the
// network: guest code on machine code, on the interpreter alone, on two CPUs (the SMP kernel), and a host
// directory. A profile from them is one for both executables, rulidot and rulic, and for every runtime identifier
// a release builds them for: their kernel, engine and host are the same. What is rulic's alone (the container
// engine, the CLI's commands) is not in it, and is compiled as it was; nor is what only another platform runs (the
// arm64 back end, the hosts of Windows and macOS) where it is made on Linux x64, as it was here.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

string repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, ".."));
string output = Path.Combine(repo, "eng", "aot-pgo.mibc");
string work = Path.Combine(repo, "artifacts", "aot-pgo");
string? dotnetPgo = null;
HashSet<string>? only = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length: output = Path.GetFullPath(args[++i]); break;
        case "--work" when i + 1 < args.Length: work = Path.GetFullPath(args[++i]); break;
        case "--dotnet-pgo" when i + 1 < args.Length: dotnetPgo = Path.GetFullPath(args[++i]); break;
        case "--only" when i + 1 < args.Length: only = [.. args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries)]; break;
        default:
            Console.Error.WriteLine("usage: aot-pgo.cs [--out FILE] [--work DIR] [--dotnet-pgo PATH] [--only NAME,...]");
            return 2;
    }
}

string rid = RuntimeInformation.RuntimeIdentifier;
string exe = OperatingSystem.IsWindows() ? ".exe" : "";
string app = Path.Combine(work, "app");
string traces = Path.Combine(work, "traces");

// 1. The build that the publish compiles, as an application of its own (its obj/ is the publish's)
Step($"the build of src/Rulidot.Cli for {rid} with Native AOT's switches, self-contained, into {Relative(app)}");
if (Directory.Exists(app)) Directory.Delete(app, recursive: true);
Run("dotnet", ["build", Path.Combine(repo, "src", "Rulidot.Cli"), "-c", "Release", "-r", rid, "--self-contained", "-p:RulidotAot=true", "-o", app, "-nologo", "-v:q"]);
string runtimeVersion = RuntimeVersionOf(Path.Combine(app, "Rulidot.Cli.runtimeconfig.json"));
Console.WriteLine($"  the runtime: Microsoft.NETCore.App {runtimeVersion}");

// 2. The kernels' copies, with their methods for the tiers
foreach (string kernel in Directory.GetFiles(app, "unkernel*.cil.dll.dll"))
    Console.WriteLine($"  {Path.GetFileName(kernel)}: AggressiveOptimization taken off {ClearAggressiveOptimization(kernel)} methods");

// 3. The workloads, a trace each
string guestDir = Path.Combine(work, "shared");
Directory.CreateDirectory(guestDir);
File.WriteAllText(Path.Combine(guestDir, "hello.txt"), string.Concat(Enumerable.Repeat("a line of text from the host\n", 4096)));
(string Name, string[] Args, string Script)[] workloads =
[
    ("machine-code", [], Shell(scale: 1)),
    ("interpreter", ["--cpu-engine", "interpreter"], Shell(scale: 5)),
    ("two-cpus", ["--cpus", "2"], Parallel()),
    ("mount", ["--mount", $"{guestDir}:/mnt"], Mount()),
];
if (Directory.Exists(traces)) Directory.Delete(traces, recursive: true);
Directory.CreateDirectory(traces);
var made = new List<string>();
foreach (var (name, extra, script) in workloads)
{
    if (only is not null && !only.Contains(name)) continue;
    Step($"workload {name}");
    string trace = Path.Combine(traces, name + ".nettrace");
    var watch = Stopwatch.StartNew();
    int status = Run(Path.Combine(app, "Rulidot.Cli" + exe), ["--distro", "none", .. extra, "--exec", script], env: new()
    {
        // The tiers, and the instrumentation of all code at its first tier, so that what runs seldom is counted too
        ["DOTNET_TieredCompilation"] = "1",
        ["DOTNET_TieredPGO"] = "1",
        ["DOTNET_TieredPGO_InstrumentOnlyHotCode"] = "0",
        ["DOTNET_TC_CallCountingDelayMs"] = "0",
        // The framework's code too (otherwise precompiled, and instrumented only once it is hot)
        ["DOTNET_ReadyToRun"] = "0",
        // The JIT's events with the instrumentation's data (JIT, Loader, Type, the diagnostic keywords and
        // JitInstrumentationData), into a file as the process runs
        ["DOTNET_EnableEventPipe"] = "1",
        ["DOTNET_EventPipeOutputPath"] = trace,
        ["DOTNET_EventPipeConfig"] = "Microsoft-Windows-DotNETRuntime:0x1F000080018:5",
        ["DOTNET_EventPipeOutputStreaming"] = "1",
        ["DOTNET_EventPipeCircularMB"] = "1024",
    }, quiet: true);
    Console.WriteLine($"  exit {status}, {watch.Elapsed.TotalSeconds:F1} s, trace {new FileInfo(trace).Length / 1048576.0:F1} MiB");
    if (status != 0) throw new InvalidOperationException($"workload {name} ended with {status}");
    made.Add(trace);
}

// 4. The profile
dotnetPgo ??= InstallDotnetPgo(runtimeVersion);
var mibcs = new List<string>();
foreach (string trace in made)
{
    string mibc = Path.ChangeExtension(trace, ".mibc");
    Step($"dotnet-pgo create-mibc {Path.GetFileName(trace)}");
    Run(dotnetPgo, ["create-mibc", "--trace", trace, "--output", mibc, "--reference", Path.Combine(app, "*.dll")], env: DotnetPgoEnvironment());
    mibcs.Add(mibc);
}
Step($"dotnet-pgo merge into {Relative(output)}");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
if (File.Exists(output)) File.Delete(output);
Run(dotnetPgo, ["merge", .. mibcs.SelectMany(m => new[] { "--input", m }), "--output", output, "--compressed"], env: DotnetPgoEnvironment());
Console.WriteLine($"  {Relative(output)}: {new FileInfo(output).Length / 1024.0:F0} KiB");
return 0;

// ---- the guest's workloads (BusyBox's sh and applets; each run ends with 0) ----

static string Shell(int scale) => $$"""
    set -e
    n() { echo $(( $1 / {{scale}} )); }
    i=0; while [ $i -lt $(n 100000) ]; do i=$((i+1)); done
    seq 1 $(n 300000) | awk '{s+=$1} END {print s}' >/dev/null
    seq 1 $(n 100000) | sort -r | tail -1 >/dev/null
    head -c $(n 16777216) /dev/urandom > /tmp/r
    md5sum /tmp/r >/dev/null; sha256sum /tmp/r >/dev/null; sha1sum /tmp/r >/dev/null
    seq 1 $(n 200000) > /tmp/t
    gzip -c /tmp/t | gzip -dc | wc -l >/dev/null
    bzip2 -c /tmp/t | bzip2 -dc | cmp - /tmp/t
    grep -c 7 /tmp/t >/dev/null; sed 's/1/x/g' /tmp/t | tr x y | cut -c1-3 | uniq | wc -l >/dev/null
    i=0; while [ $i -lt $(n 300) ]; do /bin/sh -c true; i=$((i+1)); done
    i=0; while [ $i -lt $(n 20000) ]; do read a < /proc/uptime; i=$((i+1)); done
    dd if=/dev/zero bs=65536 count=$(n 2000) 2>/dev/null | cat | cat >/dev/null
    tar cf - /bin /etc /lib 2>/dev/null | wc -c >/dev/null
    find / -xdev 2>/dev/null | wc -l >/dev/null
    ls -lR /proc/self /sys/kernel >/dev/null 2>&1 || true
    mkdir -p /tmp/d; i=0; while [ $i -lt $(n 2000) ]; do echo $i > /tmp/d/$i; i=$((i+1)); done; rm -r /tmp/d
    """;

static string Parallel() => """
    set -e
    loop() { i=0; while [ $i -lt 50000 ]; do i=$((i+1)); done; }
    loop & loop & wait
    seq 1 200000 | awk '{s+=$1} END {print s}' >/dev/null & seq 1 100000 | sort -r >/dev/null & wait
    head -c 8388608 /dev/urandom > /tmp/r
    md5sum /tmp/r >/dev/null & sha256sum /tmp/r >/dev/null & wait
    i=0; while [ $i -lt 200 ]; do /bin/sh -c true & /bin/sh -c true; wait; i=$((i+1)); done
    dd if=/dev/zero bs=65536 count=2000 2>/dev/null | cat | cat >/dev/null
    """;

static string Mount() => """
    set -e
    i=0; while [ $i -lt 200 ]; do cat /mnt/hello.txt >/dev/null; i=$((i+1)); done
    head -c 8388608 /dev/urandom > /mnt/written; md5sum /mnt/written >/dev/null; cp /mnt/written /tmp/copy; rm /mnt/written
    i=0; while [ $i -lt 500 ]; do echo $i > /mnt/f$i; i=$((i+1)); done
    ls -la /mnt >/dev/null; rm /mnt/f*
    """;

// ---- the steps ----

static string ThisFile([CallerFilePath] string path = "") => path;

static void Step(string what) => Console.WriteLine($"aot-pgo: {what}");

string Relative(string path) => Path.GetRelativePath(repo, path);

static int Run(string file, string[] arguments, Dictionary<string, string>? env = null, bool quiet = false)
{
    var start = new ProcessStartInfo(file) { RedirectStandardOutput = quiet, RedirectStandardError = quiet };
    foreach (string a in arguments) start.ArgumentList.Add(a);
    foreach (var (key, value) in env ?? []) start.Environment[key] = value;
    using var process = Process.Start(start)!;
    if (quiet)
    {
        // (read both, so that neither pipe fills; kept for an error)
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0) Console.Error.Write(stdout.Result + stderr.Result);
        return process.ExitCode;
    }
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(file)} {string.Join(' ', arguments)}: exit {process.ExitCode}");
    return 0;
}

static string RuntimeVersionOf(string runtimeConfig)
{
    using var json = JsonDocument.Parse(File.ReadAllText(runtimeConfig));
    foreach (var framework in json.RootElement.GetProperty("runtimeOptions").GetProperty("includedFrameworks").EnumerateArray())
        if (framework.GetProperty("name").GetString() == "Microsoft.NETCore.App") return framework.GetProperty("version").GetString()!;
    throw new InvalidOperationException($"{runtimeConfig}: no Microsoft.NETCore.App");
}

// dotnet-pgo of the runtime's version, from the feed of that major version: the latest build of that version
string InstallDotnetPgo(string version)
{
    string tools = Path.Combine(work, "tools", "dotnet-pgo-" + version);
    string tool = Path.Combine(tools, "dotnet-pgo" + exe);
    if (File.Exists(tool)) return tool;
    string major = version.Split('.')[0];
    Step($"dotnet-pgo {version} from the dotnet{major}-transport feed into {Relative(tools)}");
    Run("dotnet", ["tool", "install", "dotnet-pgo", "--version", version + "-*", "--tool-path", tools,
        "--add-source", $"https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet{major}-transport/nuget/v3/index.json"]);
    return tool;
}

// (dotnet-pgo is built for the runtime of its version: on a later one where only that is installed)
static Dictionary<string, string> DotnetPgoEnvironment() => new() { ["DOTNET_ROLL_FORWARD"] = "Major" };

// As KernelPrecompiler.ClearAggressiveOptimization (src/Rulidot), on a copy: the flag off every method but those
// that say they are the JIT's alone (Rulidot.JitOnlyAttribute)
static int ClearAggressiveOptimization(string assemblyPath)
{
    byte[] bytes = File.ReadAllBytes(assemblyPath);
    int cleared = 0;
    using (var pe = new PEReader(new MemoryStream(bytes, writable: false)))
    {
        var md = pe.GetMetadataReader();
        int table = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.MethodDef);
        int rowSize = md.GetTableRowSize(TableIndex.MethodDef);
        foreach (var handle in md.MethodDefinitions)
        {
            var method = md.GetMethodDefinition(handle);
            var flags = method.ImplAttributes;
            if ((flags & MethodImplAttributes.AggressiveOptimization) == 0 || IsJitOnly(md, method)) continue;
            // A row of the method table: the body's address (4 bytes), then these flags (2 bytes)
            var row = bytes.AsSpan(table + (MetadataTokens.GetRowNumber(handle) - 1) * rowSize + 4, 2);
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(row) != (ushort)flags)
                throw new InvalidDataException($"{assemblyPath}: the method table is not where its metadata says");
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(row, (ushort)(flags & ~MethodImplAttributes.AggressiveOptimization));
            cleared++;
        }
    }
    if (cleared > 0) File.WriteAllBytes(assemblyPath, bytes);
    return cleared;
}

static bool IsJitOnly(MetadataReader md, MethodDefinition method)
{
    foreach (var handle in method.GetCustomAttributes())
    {
        EntityHandle ctor = md.GetCustomAttribute(handle).Constructor;
        EntityHandle type = ctor.Kind switch
        {
            HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType(),
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)ctor).Parent,
            _ => default,
        };
        (StringHandle ns, StringHandle name) = type.Kind switch
        {
            HandleKind.TypeDefinition => (md.GetTypeDefinition((TypeDefinitionHandle)type).Namespace, md.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            HandleKind.TypeReference => (md.GetTypeReference((TypeReferenceHandle)type).Namespace, md.GetTypeReference((TypeReferenceHandle)type).Name),
            _ => (default, default),
        };
        if (!name.IsNil && $"{md.GetString(ns)}.{md.GetString(name)}" == "Rulidot.JitOnlyAttribute") return true;
    }
    return false;
}
