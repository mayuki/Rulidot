// SPDX-License-Identifier: GPL-2.0-only
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Rulidot.GuestCpu;
using Rulidot.Host;
using Rulidot.Kernel.Modules.Input;
using Rulidot.Kernel.Samples;
using Rulidot.Runtime.Compilation;

// The kernel's build (eng/build-kernel.sh) takes three things from here: the CPU's functions and the modules' control
// exports as C for Linux's link, Rilica for that link, and the file that keeps what was linked. Compiling the
// repository's kernel from that file needs neither clang nor Linux's sources.
if (args is ["--emit-glue", var header, var c])
{
    CpuContract.Generate(header, c);
    return;
}
if (args is ["--pack", var directory, var link])
{
    KernelLink.Pack(directory, link);
    return;
}

const string Link = "kernel/unkernel.link";
using var manifest = JsonDocument.Parse(File.ReadAllBytes("upstream/manifest.json"));
if (args is ["--rilica"])
{
    // (its sources, for the scripts that a kernel's build runs, then the tool)
    var prepared = Rilica.Prepare(Environment.CurrentDirectory, manifest.RootElement);
    Console.WriteLine(prepared.Directory);
    Console.WriteLine(prepared.Tool);
    Console.WriteLine(prepared.Version);
    return;
}

string output;
List<Assembly> libraries;
ModuleCatalog? catalog;
try
{
    (output, libraries) = ReadOptions(args);
    catalog = libraries.Count == 0 ? null : new ModuleCatalog(libraries);
}
catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException
    or BadImageFormatException or ReflectionTypeLoadException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"kernel-modules: {e.Message}");
    Environment.ExitCode = 1;
    return;
}
var pinned = manifest.RootElement.GetProperty("kernel");
if (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Link))) != pinned.GetProperty("sha256").GetString())
    throw new InvalidDataException($"{Link} is not the kernel that upstream/manifest.json names: build it with eng/build-kernel.sh, which records its hash, or restore the file");
if (pinned.GetProperty("kwAbiVersion").GetInt32() != KernelCpu.AbiVersion || pinned.GetProperty("rulidotAbiVersion").GetInt32() != KernelCpu.RulidotAbiVersion)
    throw new InvalidDataException("The engine and the kernel use different CPU ABIs");

var rilica = Rilica.Prepare(Environment.CurrentDirectory, manifest.RootElement);
Directory.CreateDirectory(output);
// Finish both kernels before replacing either
var stage = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N")));
try
{
    KernelLink.Unpack(Link, stage.FullName);

    // A later provider of an import module takes the place of an earlier one
    var modules = KernelModule.Builtins.ToDictionary(m => m.Name);
    var providers = new List<string> { typeof(KernelCpu).Assembly.Location, typeof(InputProvider).Assembly.Location };
    if (catalog is { Entries.Count: > 0 }) Replace("Rulidot.Kernel.Hooks.dll", catalog.EmitProvider);
    if (catalog?.InputDriver is not null) Replace("Rulidot.Kernel.InputFactory.dll", catalog.EmitInputProvider);
    void Replace(string name, Func<string, KernelModule> emit)
    {
        string path = Path.Combine(stage.FullName, name);
        var module = emit(path);
        modules[module.Name] = module;
        providers.Add(path);
    }

    var options = new List<string> { "--rulidot-runtime", typeof(WasmCompiler).Assembly.Location };
    foreach (string provider in providers) options.AddRange(["--provider", provider]);
    foreach (string section in KernelLink.Sections)
        options.AddRange(["--custom-section", $"unkernel.{section}={Path.Combine(stage.FullName, section)}"]);
    // A snapshot has the addresses that the link gave, and the numbers of the libraries' hooks. The host matches it
    // by this and the kernel's banner
    string linkedBy = $"Rilica {rilica.Version}";
    if (libraries.Count != 0)
    {
        using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var library in libraries) identity.AppendData(SHA256.HashData(File.ReadAllBytes(library.Location)));
        linkedBy += $", libraries {Convert.ToHexStringLower(identity.GetHashAndReset())[..12]}";
    }
    string linkSection = Path.Combine(stage.FullName, "link");
    File.WriteAllText(linkSection, linkedBy);
    options.AddRange(["--custom-section", $"{KernelHost.LinkSection}={linkSection}"]);

    await Task.WhenAll(KernelLink.Kernels.Select(name => Task.Run(() => Build(name))));
    foreach (string name in KernelLink.Kernels)
        File.Move(Path.Combine(stage.FullName, name + ".cil.dll.tmp"), Path.Combine(output, name + ".cil.dll"), overwrite: true);

    void Build(string name)
    {
        Console.WriteLine($"Compiling {name}.cil.dll...");
        string input = Path.Combine(stage.FullName, name + ".input.dll");
        // Every CPU of the SMP kernel is an instance of its code. UP needs no state argument on each call.
        rilica.Compile(Path.Combine(stage.FullName, name), input,
            ["--assembly-name", name + ".cil", "--state", name == "unkernel" ? "static" : "instance", .. options]);

        // ILRepack names the assembly after its output without the final extension, so keep .cil.dll before .tmp.
        string merged = Path.Combine(stage.FullName, name + ".cil.dll.tmp");
        Processes.Run("dotnet",
        [
            "tool", "run", "ilrepack", "/ndebug", $"/out:{merged}", $"/lib:{RuntimeEnvironment.GetRuntimeDirectory()}", $"/lib:{AppContext.BaseDirectory}",
            .. libraries.Select(library => $"/lib:{Path.GetDirectoryName(library.Location)}"),
            input, rilica.Runtime, .. providers, .. libraries.Select(library => library.Location),
        ]);
        var kernel = WasmCompiler.OpenKeptModule(Assembly.Load(File.ReadAllBytes(merged)))
            ?? throw new InvalidDataException($"{name}.cil.dll does not keep its module");
        foreach (var module in modules.Values) module.Validate(kernel);
    }
}
finally
{
    stage.Delete(recursive: true);
}

static (string Output, List<Assembly> Libraries) ReadOptions(string[] args)
{
    const string usage = "Usage: KernelModules [--standard | --module FILE.dll ...] [--output DIR]";
    string? standard = null;
    string? directory = null;
    var libraries = new List<Assembly>();
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--standard" or "--cpu-only" when standard is null && libraries.Count == 0:
                standard = args[i][2..];
                break;
            case "--module" when standard is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                libraries.Add(AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[++i])));
                break;
            case "--output" when directory is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                directory = args[++i];
                break;
            default:
                throw new ArgumentException(usage);
        }
    }
    if (standard is null && libraries.Count == 0) libraries.Add(typeof(Example).Assembly);
    string output = Path.GetFullPath(directory ?? Path.Combine("artifacts/kernel-modules", standard ?? ""));
    return (output, libraries);
}
