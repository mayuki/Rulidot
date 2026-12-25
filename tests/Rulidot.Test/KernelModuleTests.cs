using System.Globalization;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rulidot.Host;
using Rulidot.Networking;
using Rulidot.Runtime.Execution;

namespace Rulidot.Test;

/// <summary>The standard CPU, input, Ethernet, vsock, virtio, sound, shared memory, framebuffer, USB, Bluetooth, camera, block and serial modules and the optional procfs module.</summary>
public class KernelModuleTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (string Modules, string Stock) KernelsOrSkip(bool proc)
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "The saved kernels need guarded memory");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string stock = Path.Combine(dir.FullName, "kernel", "unkernel.wasm");
            if (!File.Exists(KernelAssembly.GetPath(stock))) continue;
            string extra = Path.Combine(dir.FullName, "artifacts", "kernel-modules", "unkernel");
            Assert.SkipUnless(!proc || File.Exists(KernelAssembly.GetPath(extra)),
                "Build the procfs module with dotnet run --project eng/kernel-modules -c Release");
            return (extra, stock);
        }
        Assert.Skip("The repository kernel was not found");
        return default;
    }

    private static void CheckBindings(string path, int cpus, bool proc)
    {
        string assembly = cpus == 1 ? KernelAssembly.GetPath(path) : KernelAssembly.GetSmpPath(path);
        string? modules = KernelAssembly.ModuleSources(Path.Combine(AppContext.BaseDirectory, "Rulidot.Kernel.Modules.dll"));
        Assert.NotNull(modules);
        Assert.Equal(modules, KernelAssembly.ModuleSources(assembly));
        Assert.NotEqual(modules, KernelAssembly.CpuSources(assembly));
        var kernel = KernelHost.KeptModule(assembly);
        Assert.NotNull(kernel);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Module == "kw_emu");
        Assert.DoesNotContain(kernel.Exports, e => e.Name.StartsWith("kw_emu_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kw_emu_", StringComparison.Ordinal));
        Assert.Equal(15, kernel.FunctionImports.Count(f => f.Module == "rulidot_cpu"));
        Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_cpu" && f.Name == "Run");
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwinput_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Change", "Interrupt" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_input" && f.Name == call);
        foreach (string call in new[] { "Init", "Up", "Down", "Interrupt", "Poll", "Transmit", "Drain" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_net" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_net_", StringComparison.Ordinal));
        foreach (string relay in new[] { "probe", "pending", "batch", "fill", "send", "sendv" })
            Assert.DoesNotContain(kernel.Exports, e => e.Name == "rulidot_net_" + relay);
        foreach (string operation in new[] { "allocate_skb", "gro", "head", "fragment" })
            Assert.Contains(kernel.Exports, e => e.Name == "rulidot_net_" + operation);
        foreach (string call in new[] { "Init", "Interrupt", "Transmit", "Drain", "Receive", "Keep" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_vsock" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_vsock_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwvsock_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Features", "Accept", "Config", "Status", "FindQueues", "DeleteQueues", "Notify", "Interrupt" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_virtio" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_virtio_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwvirtio_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Interrupt", "Work", "Export", "Release", "Closed" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_shm" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_shm_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwshm_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Open", "Release", "CheckVar", "SetPar", "Mmap", "Restored" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_fb" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_fb_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwfb_", StringComparison.Ordinal));
        foreach (string suffix in new[] { "words", "option", "text", "close" })
            Assert.Contains(kernel.Exports, e => e.Name == $"rulidot_fb_{suffix}");
        foreach (string call in new[] { "Init", "Interrupt", "Restored", "Startup", "Shutdown", "Configure", "Break", "TxEmpty", "SetSignals", "StartTx", "StopRx", "Throttle" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_serial" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_serial_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwserial_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Service", "Follow", "Up", "Down", "Transmit", "Purge", "Restored" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_bt" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_bt_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwbt_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Queue", "Interrupt" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_blk" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_block_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwblk_", StringComparison.Ordinal));
        foreach (string operation in new[] { "add_disk", "end", "enqueue", "dequeue" })
            Assert.Contains(kernel.Exports, e => e.Name == "rulidot_blk_" + operation);
        Assert.Contains(kernel.Exports, e => e.Name == "kw_tcp_relay_v1");
        foreach (string call in new[] { "Init", "Open", "Prepare", "Release", "Start", "Stop", "Kick", "Tick" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_snd" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_sound_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwsnd_", StringComparison.Ordinal));
        foreach (string operation in new[] { "card", "limit", "arm", "elapsed", "silence" })
            Assert.Contains(kernel.Exports, e => e.Name == "rulidot_snd_" + operation);
        foreach (string call in new[] { "Init", "EnumFormat", "TryFormat", "SetFormat", "GetFormat", "FrameSize", "FrameInterval", "Parm", "Buffers",
            "Prepare", "Stream", "Tick", "Control", "Frame" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_cam" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_camera_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwcam_", StringComparison.Ordinal));
        foreach (string operation in new[] { "allocate", "setup", "publish", "take", "done", "timer_start" })
            Assert.Contains(kernel.Exports, e => e.Name == "rulidot_cam_" + operation);
        var initrd = KernelHost.GetBundledBoot(kernel).Initrd;
        Assert.NotNull(initrd);
        foreach (string name in new[] { "Rulidot keyboard", "Rulidot mouse", "Rulidot tablet" })
        {
            byte[] label = System.Text.Encoding.UTF8.GetBytes($"Identifier \"{name}\"");
            Assert.True(initrd.AsSpan().IndexOf(label) >= 0, $"Missing X.Org identifier for {name}");
        }
        Assert.True(initrd.AsSpan().IndexOf("platform-rulidot-cam-video-index"u8) >= 0, "Missing the camera's udev entry");
        Assert.True(initrd.AsSpan().IndexOf("platform-kwcam"u8) < 0, "The rc script names upstream's camera");
        foreach (string call in new[] { "Count", "Name", "Invoke" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_modules" && f.Name == call);
        foreach (string module in new[] { "rulidot_modules", "rulidot_cpu", "rulidot_input", "rulidot_net", "rulidot_vsock", "rulidot_virtio", "rulidot_snd", "rulidot_shm", "rulidot_bt", "rulidot_cam", "rulidot_blk", "rulidot_serial" })
        foreach (string suffix in new[] { "words", "option", "text", "close" })
            Assert.Contains(kernel.Exports, e => e.Name == $"{module}_{suffix}");

        foreach (string call in new[] { "Init", "Interrupt", "Resync", "Restored", "Enqueue", "Dequeue", "HubStatus", "HubControl" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_usb" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_usb_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwusb_", StringComparison.Ordinal));
        foreach (string suffix in new[] { "words", "option", "text", "close", "link", "finish" })
            Assert.Contains(kernel.Exports, e => e.Name == $"rulidot_usb_{suffix}");

        using var pe = new PEReader(File.OpenRead(assembly));
        var md = pe.GetMetadataReader();
        string[] types = [.. md.TypeDefinitions.Select(h => md.GetString(md.GetTypeDefinition(h).Name))];
        Assert.Contains("KernelCpu", types);
        Assert.DoesNotContain("KwEmu", types);
        Assert.Contains("InputImports", types);
        Assert.Contains("RulidotNetDriver", types);
        Assert.Contains("RulidotVsockDriver", types);
        Assert.Contains("RulidotVirtioDriver", types);
        Assert.Contains("RulidotSoundDriver", types);
        Assert.Contains("RulidotShmDriver", types);
        Assert.Contains("RulidotBtDriver", types);
        Assert.Contains("RulidotCamDriver", types);
        Assert.Contains("RulidotBlkDriver", types);
        Assert.Contains("RulidotSerialDriver", types);
        Assert.Contains("RulidotInputDriver", types);
        Assert.Contains("RulidotFbDriver", types);
        Assert.Contains("RulidotUsbDriver", types);
        Assert.Equal(proc, types.Contains("Hooks"));
        Assert.Equal(proc, types.Contains("Example"));
        Assert.DoesNotContain(md.AssemblyReferences, h => md.GetString(md.GetAssemblyReference(h).Name)
            is "KernelBindings" or "Rulidot.Kernel.Cpu" or "Rulidot.Kernel.CpuModule" or "Rulidot.Kernel.Modules"
            or "Rulidot.Kernel.Hooks" or "Rulidot.Kernel.Samples");
    }

    private static async Task<string> ReadAsync(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-c", command], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput;
    }

    private static async Task<long> ClockAsync(LinuxMachine machine)
    {
        string value = await ReadAsync(machine, "cat /proc/rulidot_clock");
        const string prefix = "monotonic_ns ";
        Assert.StartsWith(prefix, value);
        return long.Parse(value.AsSpan(prefix.Length), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task WithoutVsockTheKernelBootsWithoutRegisteringTheTransport()
    {
        await using var machine = BootedMachine.CreateOrSkip(options => options with { EnableVsock = false });
        await machine.StartAsync(Token);
        await BootedMachine.WaitForShellAsync(machine);
        Assert.Null(machine.Vsock);
        machine.SendConsoleInput("dmesg | grep 'no host vsock'\r");
        await machine.WaitForConsoleOutputAsync("rulidot-vsock: no host vsock", BootedMachine.CommandTimeout, Token);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task CpuModuleRunsWithoutProcfsModule(int cpus, bool saved)
    {
        var (_, stock) = KernelsOrSkip(proc: false);
        if (!saved) stock = TestKernels.WasmOrSkip();
        if (saved) CheckBindings(stock, cpus, proc: false);
        using var network = new NetStack();
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = stock, UseKernelAssembly = saved, MemoryMiB = 128, Cpus = cpus, CpuEngine = GuestCpuEngine.Interpreter,
            Hypervisor = GuestCpuHypervisor.Off, Network = network, SerialPorts = 1,
        });
        await machine.StartAsync(Token);
        Assert.Equal("aarch64\n500500\n", await ReadAsync(machine,
            "test ! -e /proc/rulidot_clock && uname -m && seq 1 1000 | awk '{ s += $1 } END { print s }'"));
        Assert.Equal(cpus, machine.CpusStarted);
        string interrupts = await ReadAsync(machine, "cat /proc/interrupts");
        Assert.Contains("rulidot-vsock", interrupts);
        Assert.Contains("rulidot-serial", interrupts);
        await ReadAsync(machine, "test -c /dev/ttyACM0 && test ! -e /dev/ttyACM1 && stty -F /dev/ttyACM0 raw && printf serial > /dev/ttyACM0");
        byte[] line = new byte[6];
        await machine.SerialPorts[0].Stream.ReadExactlyAsync(line, Token);
        Assert.Equal("serial"u8, line);
        Assert.Equal(saved, machine.GuestCpuIsOfTheKernelsAssembly);
        await ReadAsync(machine, "ping -c 1 -W 3 10.0.2.2");
        Assert.True(network.Statistics.FramesToGuest > 0);
        Assert.Null(machine.Input);
        Assert.Equal("", await ReadAsync(machine, "test ! -e /dev/input/event0"));
        Assert.Contains("interpreter alone", machine.GuestCodeRunner);
        var counters = machine.GuestCpuCounters!;
        Assert.True(counters["runs"] > 0);
        Assert.Equal(0, counters["blocks"]);
    }

    [Fact]
    public async Task AndroidKernelHasTheStandardModulesAndBothBinderDevices()
    {
        var (_, stock) = KernelsOrSkip(proc: false);
        string directory = Path.Combine(Path.GetDirectoryName(stock)!, "android");
        string kernel = Path.Combine(directory, "unkernel.wasm");
        var module = Runtime.Wasm.WasmModule.Parse(File.ReadAllBytes(kernel));
        Assert.True(module.IsMemory64);
        Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(module, KernelAssembly.GetPath(kernel)));
        // The Binder bundle still links three providers and uses direct host
        // callbacks for the devices that moved to C# drivers in Linux 7.4.
        foreach (string name in new[] { "rulidot_cpu", "rulidot_input", "rulidot_net" })
        {
            Assert.Contains(module.FunctionImports, f => f.Module == name);
            foreach (string suffix in new[] { "words", "option", "text", "close" })
                Assert.Contains(module.Exports, e => e.Name == $"{name}_{suffix}");
        }
        Assert.Contains(module.FunctionImports, f => f.Name == "wasm_driver_block_info");
        Assert.Contains(module.FunctionImports, f => f.Name == "wasm_driver_shm_attach");
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = kernel, MemoryMiB = 192, Hypervisor = GuestCpuHypervisor.Off,
        });
        await machine.StartAsync(Token);
        Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
        // Settings parses the build number and weekday before showing the kernel release.
        string version = await ReadAsync(machine, "test -c /dev/binder && test -c /dev/hwbinder && uname -v");
        Assert.Matches(@"^#[0-9]+ .*(Sun|Mon|Tue|Wed|Thu|Fri|Sat) ", version);
    }

    [Fact]
    public void Android17ReportsTheBundledKernelConfiguration()
    {
        var (_, stock) = KernelsOrSkip(proc: false);
        string directory = Path.GetDirectoryName(stock)!;
        string guest = Path.Combine(directory, "..", "src", "Rulidroid", "api37", "prebuilt", "config.gz");
        using var gzip = new GZipStream(File.OpenRead(guest), CompressionMode.Decompress);
        using var config = new MemoryStream();
        gzip.CopyTo(config);
        Assert.Equal(File.ReadAllBytes(Path.Combine(directory, "android", "linux.config")), config.ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProcFilesRunInTheSavedKernelAndSurviveRestore(int cpus)
    {
        var (modules, stockKernel) = KernelsOrSkip(proc: true);
        CheckBindings(modules, cpus, proc: true);
        var options = new LinuxMachineOptions { KernelPath = modules, MemoryMiB = 128, Cpus = cpus };
        const string hello = "Hello from a C# kernel module!\n";
        KernelSnapshot snapshot;
        long before;
        await using (var machine = LinuxMachine.Create(options))
        {
            await machine.StartAsync(Token);
            Assert.True(machine.Timings!.Precompiled);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
            Assert.StartsWith("Linux version ", await ReadAsync(machine, "cat /proc/version"));
            Assert.Equal(cpus, machine.CpusStarted);
            Assert.Equal("1\n", await ReadAsync(machine, "dmesg | grep -Fc 'Rulidot C# example initialized'"));
            Assert.Equal("444\n", await ReadAsync(machine, "stat -c %a /proc/rulidot_hello"));
            Assert.Equal(hello, await ReadAsync(machine, "dd if=/proc/rulidot_hello bs=1 2>/dev/null"));
            before = await ClockAsync(machine);
            Assert.True(before > 0);
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        await using (var restored = LinuxMachine.Create(options with { Restore = snapshot }))
        {
            await restored.StartAsync(Token);
            Assert.True(await ClockAsync(restored) > before);
            Assert.Equal("1\n", await ReadAsync(restored, "dmesg | grep -Fc 'Rulidot C# example initialized'"));
            Assert.Equal(hello, await ReadAsync(restored, "cat /proc/rulidot_hello"));
        }

        // Linux has the numbers of the module's hooks in its memory. The stock kernel must reject this snapshot.
        await using var stock = LinuxMachine.Create(options with { KernelPath = stockKernel, Restore = snapshot });
        var error = await Assert.ThrowsAsync<SnapshotException>(() => stock.StartAsync(Token));
        Assert.Contains("another kernel build", error.Message);
    }
}
