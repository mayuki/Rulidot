using System.Text;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Networking;
using Rulidot.Runtime.Wasm;

namespace Rulidot;

/// <summary>Receives console output. Called on a kernel thread.</summary>
public delegate void ConsoleOutputHandler(ReadOnlySpan<byte> data);

/// <summary>The state of a <see cref="LinuxMachine"/>.</summary>
public enum LinuxMachineState
{
    /// <summary>Created but not started.</summary>
    Created,
    /// <summary>Loading the kernel (or precompiling it first) and starting it.</summary>
    Starting,
    /// <summary>The kernel is running.</summary>
    Running,
    /// <summary>A stop was requested.</summary>
    Stopping,
    /// <summary>Ended by power off, halt or restart, or stopped by the host.</summary>
    Stopped,
    /// <summary>Ended by a panic, a trap, a host error or a failed start.</summary>
    Faulted,
}

public sealed record LinuxMachineOptions
{
    /// <summary>
    /// The kernel: its saved assembly (<see cref="KernelAssembly"/>, <c>kernel/unkernel.cil.dll</c>), whose
    /// <c>.cil.dll</c> may be left out. The SMP kernel's is found beside it (<see cref="KernelAssembly.GetSmpPath"/>).
    /// When null, <see cref="LinuxMachine.FindKernel"/> looks for one. An application that has the kernel linked into it
    /// (Native AOT) runs that one, whatever this says.
    /// </summary>
    public string? KernelPath { get; init; }
    /// <summary>
    /// Guest memory in MiB: up to 1 TiB. The host's memory is taken as the guest touches it. The kernel's code accesses
    /// it without bounds checks: address space that it can reach is reserved behind the memory (8 GiB, inaccessible, and
    /// more for a memory of more than 4 GiB), and an access out of bounds (a bug in the kernel) stops the whole
    /// process with an access violation. A process that cannot reserve the address space runs no machine.
    /// </summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>The kernel command line. When null, the bundled one is used.</summary>
    public string? CommandLine { get; init; }
    /// <summary>Parameters appended to the command line (the given one or the bundled one), such as <c>kw.wayland=1</c>.</summary>
    public string? ExtraCommandLine { get; init; }
    /// <summary>The initramfs. Null uses the bundled one; an empty array means none.</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>The console size.</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; } = (80, 24);
    /// <summary>Console output (raw bytes).</summary>
    public ConsoleOutputHandler? ConsoleOutput { get; init; }
    /// <summary>
    /// The maximum number of characters of console output kept for <see cref="LinuxMachine.ConsoleText"/> and
    /// <see cref="LinuxMachine.WaitForConsoleOutputAsync"/>. 0 disables the capture.
    /// </summary>
    public int ConsoleCaptureLimit { get; init; } = 1024 * 1024;
    /// <summary>Host errors (panics, traps, fatal errors). The exit reason is also in <see cref="LinuxMachine.ExitResult"/>.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Verbose host diagnostics.</summary>
    public Action<string>? Trace { get; init; }
    /// <summary>
    /// A distro image file (an erofs or ext4 file system labelled kwroot, see <see cref="DistroImages"/>), attached
    /// read-only as the first disk. The bundled base initramfs mounts it under an overlay root and runs its init;
    /// changes to the root go to the data disk when there is one, else to memory.
    /// </summary>
    public string? DistroImage { get; init; }
    /// <summary>Disks attached after the distro image. The caller keeps ownership and disposes them.</summary>
    public IReadOnlyList<IBlockDevice> Disks { get; init; } = [];
    /// <summary>
    /// The persistent data disk (an ext4 file system labelled kwdata, mounted at /data), attached last. A missing file
    /// is created from the kernel's bundled template.
    /// </summary>
    public string? DataDiskPath { get; init; }
    /// <summary>Offer the vsock device, which <see cref="LinuxMachine.ExecuteAsync"/> and <see cref="LinuxMachine.SpawnAsync"/> need.</summary>
    public bool EnableVsock { get; init; } = true;
    /// <summary>
    /// Use the guest kernel's TCP relay for <see cref="LinuxMachine.ConnectGuestAsync"/> and port forwards
    /// once kwtty has answered. Older kernels keep using kwtty CONNECT. On by default; set RULIDOT_KERNEL_RELAY=0 to opt out.
    /// </summary>
    public bool EnableKernelTcpRelay { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_KERNEL_RELAY") != "0";
    /// <summary>
    /// Offer kwshm (/dev/kwshm in the guest, <see cref="LinuxMachine.Shm"/> on the host): guest shmem files read and
    /// written in place. The guest's Wayland relay passes its apps' buffers to the host through it. Off by default.
    /// </summary>
    public bool EnableShm { get; init; }
    /// <summary>
    /// Offer a virtual keyboard, relative mouse and absolute pointer as Linux evdev devices.
    /// Send events through <see cref="LinuxMachine.Input"/>. Off by default.
    /// </summary>
    public bool EnableInput { get; init; }
    /// <summary>
    /// Offer a USB host controller with this many ports, at most 8 (<see cref="LinuxMachine.Usb"/>): the root hub
    /// of the guest's <c>usb1</c> and, for SuperSpeed devices, <c>usb2</c>. <see cref="UsbDevice"/>s that the
    /// application attaches appear to the guest's drivers and usbfs programs as devices on a cable. Zero, the
    /// default, for none.
    /// </summary>
    public int UsbPorts { get; init; }
    /// <summary>
    /// Offer a display as the guest's <c>/dev/fb0</c> (<see cref="LinuxMachine.Framebuffer"/> on the host): 32-bit
    /// XRGB8888 pixels that the host reads in place while a guest program has the device open. Null, the default,
    /// for none.
    /// </summary>
    public FramebufferOptions? Framebuffer { get; init; }
    /// <summary>
    /// The serial ports to offer, 0 to 4: <c>/dev/ttyACM0</c> and up in the guest. A guest program's bytes and modem
    /// signals reach the host's code through <see cref="LinuxMachine.SerialPorts"/>. None by default.
    /// </summary>
    public int SerialPorts { get; init; }

    /// <summary>
    /// Offer the Bluetooth transport: the guest has <c>hci0</c> while a controller is attached with
    /// <see cref="LinuxMachine.Bluetooth"/> (docs/bluetooth.md). Off by default.
    /// </summary>
    public bool EnableBluetooth { get; init; }
    /// <summary>
    /// Offer a virtio-gpu device with this display (/dev/dri/card0 and renderD128 in the guest,
    /// <see cref="LinuxMachine.Gpu"/> on the host): KMS for the guest's programs on one scanout. The guest renders in
    /// software, or with <see cref="VirtioGpuOptions.Virgl"/>, where the host can, on the host's OpenGL. Null, the
    /// default, for none.
    /// </summary>
    public VirtioGpuOptions? Gpu { get; init; }
    /// <summary>
    /// Offer rlcdev: character devices of the guest (<c>/dev/NAME</c>) whose open, read, write, ioctl, poll and close
    /// <see cref="ManagedDevice"/>s answer (<see cref="LinuxMachine.ManagedDevices"/>; docs/managed-devices.md). The
    /// nodes of <see cref="ManagedDevicesOptions.Devices"/> are there before the guest's init runs. Null, the default,
    /// offers nothing. The kernel needs the rlcdev driver; a machine with managed devices cannot be in a snapshot yet.
    /// </summary>
    public ManagedDevicesOptions? ManagedDevices { get; init; }
    /// <summary>
    /// Offer a virtio balloon for free page reporting (on by default; <see cref="LinuxMachine.FreePageReporting"/>):
    /// the guest's kernel tells the host which of its memory is free, and the host gives the physical memory behind it
    /// back to the operating system. Without it, memory the guest used once stays in this process's working set while
    /// the machine runs, up to <see cref="MemoryMiB"/>, though the guest has freed it.
    /// </summary>
    public bool FreePageReporting { get; init; } = true;
    /// <summary>
    /// The guest's Ethernet device, e.g. <c>new NetStack(new NetStackOptions { HostLoopback = true })</c> (a user-mode
    /// NAT: the guest is 10.0.2.15 and reaches what this process can reach). Null for no network. The caller keeps
    /// ownership and disposes it.
    /// </summary>
    public INetworkDevice? Network { get; init; }
    /// <summary>
    /// Offer a sound card (<see cref="LinuxMachine.Sound"/>; docs/sound.md): ALSA card 0 (<c>hw:0,0</c>) and OSS
    /// <c>/dev/dsp</c> in the guest, whose playback goes to <see cref="SoundOptions.Output"/> (the host's speakers
    /// from Rulidot.Audio's <c>HostAudio.OpenOutput</c>, a WAV file, code of the application's) and whose capture,
    /// with <see cref="SoundOptions.Input"/>, comes from it. Null, the default, for none. The caller keeps ownership
    /// of the sink and source and disposes them.
    /// </summary>
    public SoundOptions? Sound { get; init; }
    /// <summary>
    /// Offer a camera (<see cref="LinuxMachine.Camera"/>): the V4L2 capture device <c>/dev/video0</c> in the guest,
    /// whose frames come from this source, e.g. <see cref="CameraSources.TestPattern"/> or code of the
    /// application's. An <see cref="ICameraEncoder"/> also offers its H.264 stream. Null, the default, for none.
    /// The caller keeps ownership of the source.
    /// </summary>
    public ICameraSource? Camera { get; init; }
    /// <summary>
    /// How the kernel's CPU engine (kernel/cpu, docs/guest-cpu-engine.md) runs the guest's code: by its interpreter
    /// alone, with blocks of hot code as CIL, or with blocks as machine code of its own. Default: the best this
    /// process can have. One that it cannot have gives way to the next, and the log says so
    /// (<see cref="LinuxMachine.GuestCodeRunner"/> tells what runs).
    /// </summary>
    public GuestCpuEngine CpuEngine { get; init; }
    /// <summary>
    /// Whether the kernel's CPU runs the guest's code in a virtual machine of the host's hypervisor: off, auto (where
    /// this process can have one, and the log says why not where it cannot), or required (the machine does not start
    /// without one). It is for Windows on x64 with the Windows Hypervisor Platform turned on and Linux on x64 with
    /// KVM (/dev/kvm that the user may open), with machine code (<see cref="CpuEngine"/>); and, with the guest's code
    /// unchanged, for Windows on arm64 with the same platform (from Windows 11 24H2 on; one machine of a process at a
    /// time) and for macOS on Apple silicon (Hypervisor.framework), where the process's executable is signed with the
    /// entitlement <c>com.apple.security.hypervisor</c>. Default: what the environment variable RULIDOT_HYPERVISOR
    /// says, else off.
    /// </summary>
    public GuestCpuHypervisor Hypervisor { get; init; }
    /// <summary>
    /// With <see cref="Hypervisor"/>: latency (the virtual machine's processor stays in it and takes a core of the
    /// host's beside the kernel's while the guest runs: the fastest) or efficiency (microseconds for each of the guest's
    /// system calls and faults, and no core waits). Default: RULIDOT_HYPERVISOR_MODE, else latency.
    /// </summary>
    public GuestCpuHypervisorMode HypervisorMode { get; init; }
    /// <summary>
    /// The guest's CPUs (1 to <see cref="KernelHost.MaxCpus"/>). One, the default, runs the UP kernel. More run the SMP
    /// kernel beside it (<see cref="KernelAssembly.GetSmpPath"/>): every CPU is an instance of that kernel on one
    /// shared memory with threads of its own, so the guest's programs run at the same time, on as many of the
    /// host's processors. Without an SMP kernel the machine has one CPU.
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>
    /// Wake a guest task's thread on the processor of the task that hands over to it (Linux; ignored elsewhere): see
    /// <see cref="KernelOptions.PlaceTasks"/>. On by default.
    /// </summary>
    public bool PlaceTasks { get; init; } = true;
    /// <summary>
    /// Run the kernel precompiled to native code (ReadyToRun, see <see cref="KernelPrecompiler"/>) instead of leaving
    /// its assembly to the JIT: guest code runs a few percent faster (a tenth right after the start), and the kernel starts
    /// without compiling. The image is cached; when it is missing, <see cref="LinuxMachine.StartAsync"/> builds it first
    /// (about ten seconds, and crossgen2 is downloaded the first time). If that fails, the assembly runs as it is.
    /// Off by default, so that nothing is built or downloaded unasked.
    /// </summary>
    public bool Precompile { get; init; }
    /// <summary>Where precompiled kernels are kept, where crossgen2 comes from, progress.</summary>
    public KernelPrecompilerOptions? PrecompilerOptions { get; init; }
    /// <summary>
    /// Resume this snapshot (<see cref="LinuxMachine.SnapshotAsync"/>) instead of booting. It needs the same kernel, the
    /// same disks unchanged (<see cref="DistroImage"/>, <see cref="Disks"/> and <see cref="DataDiskPath"/> as they were;
    /// <see cref="KernelSnapshot.DistroDisk"/> names the distro image) and the same devices (<see cref="EnableVsock"/>,
    /// <see cref="Network"/> with the same MAC, <see cref="EnableShm"/>, <see cref="EnableInput"/>, <see cref="Framebuffer"/>, <see cref="UsbPorts"/>, <see cref="EnableBluetooth"/>, <see cref="Camera"/>, <see cref="FreePageReporting"/>, <see cref="Sound"/> with or
    /// without its <see cref="SoundOptions.Input"/>; no <see cref="Gpu"/>), and runs on the
    /// snapshot's CPUs: <see cref="Cpus"/>, <see cref="MemoryMiB"/>, <see cref="CommandLine"/>,
    /// <see cref="ExtraCommandLine"/> and <see cref="Initrd"/> do not apply. <see cref="LinuxMachine.StartAsync"/> fails
    /// with a <see cref="SnapshotException"/> naming what does not match. Mounts survive, given their file systems again
    /// (<see cref="RestoreMounts"/>); programs and port forwards of the old machine do not (their vsock connections are
    /// reset in the guest), nor do the guest's TCP connections.
    /// </summary>
    public KernelSnapshot? Restore { get; init; }
    /// <summary>
    /// With <see cref="Restore"/>: the file system for each mount the snapshot has (<see cref="VsockSnapshot.Mounts"/>), by
    /// guest path and read-only as it was: a host directory (<c>new HostMount(directory, guestPath)</c>) or a
    /// <see cref="ManagedFileSystem"/> (<c>new HostMount(fileSystem, guestPath)</c>). Each continues where it was, with
    /// the guest's open files opened again on it by path (what a <see cref="ManagedFile"/> held is not in the snapshot:
    /// the file system keeps what it needs), and is in <see cref="LinuxMachine.Mounts"/> once the machine started. A
    /// restore without one for each mount of the snapshot, or with one for a path the snapshot has nothing mounted at,
    /// is refused (<see cref="LinuxMachine.MountAsync(string, string, bool, CancellationToken)"/> mounts more).
    /// </summary>
    public IReadOnlyList<HostMount> RestoreMounts { get; init; } = [];

    /// <summary>
    /// Host commands: methods of the host that the guest runs as programs (<see cref="HostCommand"/>), served from the
    /// start. Their names are in the guest's /run/kw/bin once its kwtty answers (<see cref="LinuxMachine.SpawnAsync"/>
    /// and <see cref="LinuxMachine.ExecuteAsync"/> wait for that: <see cref="HostCommandTable.Ready"/>), and their paths
    /// from the first process on where the initramfs can carry a link (in the base shell's root, or under a directory
    /// that the kw layer above a distro's root has, such as /usr/bin or /usr/local/bin), else from the first sync.
    /// With <see cref="Restore"/>, what the snapshot's guest had is replaced by these. Needs <see cref="EnableVsock"/>.
    /// <see cref="LinuxMachine.Commands"/> adds and removes commands while the machine runs.
    /// </summary>
    public IReadOnlyList<HostCommand> Commands { get; init; } = [];
}

/// <summary>Statistics of the running kernel.</summary>
/// <param name="TaskSwitches">Switches from one guest task to another.</param>
/// <param name="TaskThreads">Host threads started for tasks (a dead task's thread runs the next new task).</param>
/// <param name="Idles">Times the kernel had nothing to run and waited for an event.</param>
/// <param name="TasksStarted">Tasks started: the guest's processes and threads, and the kernel's own threads.</param>
public sealed record LinuxMachineStatistics(long TaskSwitches, int TaskThreads, long Idles, int TasksStarted = 0);

/// <summary>
/// A virtual machine that runs the unkernel Linux kernel, compiled to CIL.
/// An instance can be started only once.
/// </summary>
public sealed class LinuxMachine : IAsyncDisposable
{
    private readonly LinuxMachineOptions _options;
    // The kernel's saved assembly, or the SMP kernel's; null: the kernel is linked into the application
    private readonly string? _kernelAssemblyPath;
    private readonly bool _precompile;
    private readonly KernelHost _host;
    private readonly TaskCompletionSource<ExitResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExitResult? _exitResult; // (under _lock: there from the last change of the state on, before _completion has it)
    private readonly Lock _lock = new();
    private LinuxMachineState _state = LinuxMachineState.Created;
    private Task? _starting;
    private bool _completed;

    // Captured console output (positions count characters from the start of the output)
    private readonly StringBuilder _console = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _consoleBase;
    private long _readPosition;
    private TaskCompletionSource _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<IBlockDevice> _ownedDisks = [];

    private LinuxMachine(string kernelPath, LinuxMachineOptions options)
    {
        _options = options;
        KernelPath = kernelPath;
        if (options.Commands.Count > 0 && !options.EnableVsock)
            throw new HostCommandException("ENODEV", "host commands need the vsock device (LinuxMachineOptions.EnableVsock)");
        if (options.Commands.GroupBy(c => c.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new ArgumentException($"two host commands are named {twice.Key}", nameof(options));
        // A restored machine runs on the snapshot's CPUs (each task is held on the CPU it ran on)
        int cpus = options.Restore?.Cpus ?? options.Cpus;
        StartTrace.Mark("machine: to be made");
        (var module, _kernelAssemblyPath, _precompile) = OpenKernel(kernelPath, options);
        StartTrace.Mark("machine: kernel opened");
        KernelTcpRelayEnabled = options.EnableKernelTcpRelay && module.Exports.Any(e => e.Name == "kw_tcp_relay_v1");
        var disks = new List<IBlockDevice>();
        try
        {
            if (options.DistroImage is { } distro)
            {
                var image = new FileBlockDevice(distro, readOnly: true) { SnapshotKind = "distro" };
                _ownedDisks.Add(image);
                disks.Add(image);
            }
            disks.AddRange(options.Disks);
            if (options.DataDiskPath is { } data)
            {
                if (!File.Exists(data) && options.Restore is not null)
                    throw new SnapshotException($"snapshot: the data disk {data} does not exist");
                if (!File.Exists(data))
                {
                    var template = KernelHost.GetBundledDataDiskTemplate(module)
                        ?? throw new InvalidOperationException($"the data disk {data} does not exist and the kernel has no data disk template to create it from");
                    KwsparseImage.Parse(template).WriteImageFile(data);
                }
                var disk = new FileBlockDevice(data);
                _ownedDisks.Add(disk);
                disks.Add(disk);
            }
        }
        catch
        {
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }

        _host = new KernelHost(module, new KernelOptions
        {
            MemoryMiB = options.MemoryMiB,
            Cpus = cpus,
            CommandLine = options.CommandLine,
            ExtraCommandLine = options.ExtraCommandLine,
            Initrd = WithBootLinks(module, options),
            ConsoleSize = options.ConsoleSize,
            ConsoleOutput = OnConsoleOutput,
            Log = options.Log ?? (_ => { }),
            Trace = options.Trace,
            Disks = disks,
            EnableVsock = options.EnableVsock,
            EnableShm = options.EnableShm,
            EnableInput = options.EnableInput,
            Framebuffer = options.Framebuffer,
            UsbPorts = options.UsbPorts,
            EnableBluetooth = options.EnableBluetooth,
            SerialPorts = options.SerialPorts,
            FreePageReporting = options.FreePageReporting,
            Gpu = options.Gpu,
            ManagedDevices = options.ManagedDevices,
            Network = options.Network,
            Sound = options.Sound,
            Camera = options.Camera,
            CpuEngine = options.CpuEngine,
            Hypervisor = options.Hypervisor,
            HypervisorMode = options.HypervisorMode,
            PlaceTasks = options.PlaceTasks,
            Restore = options.Restore,
            RestoreMounts = options.RestoreMounts,
        });
        Commands = new HostCommandTable(this, _host.Vsock, options.Log);
        try
        {
            Commands.Initialize(options.Commands, options.Restore?.Devices.Vsock);
        }
        catch
        {
            _host.Dispose();
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }
        _host.CommandSnapshots = Commands.Save;
    }

    /// <summary>
    /// The initramfs to boot: the given or bundled one, with the boot links of the commands' paths appended
    /// (<see cref="HostCommandTable.BuildBootLinks"/>). A restore unpacks none.
    /// </summary>
    private static byte[]? WithBootLinks(WasmModule module, LinuxMachineOptions options)
    {
        if (options.Restore is not null || !options.Commands.Any(c => c.Paths.Count > 0) || options.Initrd is { Length: 0 }) return options.Initrd;
        var bundled = KernelHost.GetBundledBoot(module);
        if ((options.Initrd ?? bundled.Initrd) is not { Length: > 0 } initrd) return options.Initrd;
        // The base shell's root is the initramfs; a distro's is an overlay with the initramfs's kw layer above it
        string cmdline = $"{options.CommandLine ?? bundled.CommandLine} {options.ExtraCommandLine}";
        bool baseRoot = options.DistroImage is null || cmdline.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("kw.root=base");
        if (HostCommandTable.BuildBootLinks(initrd, options.Commands, baseRoot, out var linked) is not { } links) return options.Initrd;
        options.Trace?.Invoke($"[host] host commands: links at boot for {string.Join(", ", linked)}");
        // The next archive starts on a 4-byte boundary (the kernel skips the zeros between archives)
        return [.. initrd, .. new byte[(4 - initrd.Length % 4) % 4], .. links];
    }

    /// <summary>Makes a machine of a kernel, which <see cref="StartAsync"/> starts.</summary>
    /// <exception cref="FileNotFoundException">There is no kernel.</exception>
    /// <exception cref="InvalidDataException">The kernel's assembly was made of other sources than this build of Rulidot (<see cref="KernelAssemblyStatus.Stale"/>), or is none.</exception>
    public static LinuxMachine Create(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        string path = options.KernelPath ?? FindKernel()
            ?? throw new FileNotFoundException("the kernel was not found: set LinuxMachineOptions.KernelPath or RULIDOT_KERNEL, reference the Rulidot.Kernel package (kernel/unkernel.cil.dll beside the application), or run from the repository (kernel/unkernel.cil.dll)");
        return new LinuxMachine(path, options);
    }

    /// <summary>
    /// Finds the default kernel: the RULIDOT_KERNEL environment variable, then kernel/unkernel.cil.dll (the
    /// repository's, or the one the Rulidot.Kernel package lays beside the application) or artifacts/unkernel.cil.dll in
    /// the current directory or the application directory or any of their parents. Where there is none and the process has
    /// the kernel linked into it (Native AOT), where the file would be beside the application: a machine of that path runs
    /// the linked kernel.
    /// </summary>
    public static string? FindKernel()
    {
        // (one that is there but is no kernel to run, a WebAssembly file, is for Create to refuse)
        if (Environment.GetEnvironmentVariable("RULIDOT_KERNEL") is { Length: > 0 } env && (File.Exists(env) || IsKernelThere(env))) return env;
        foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
            {
                foreach (var folder in (ReadOnlySpan<string>)["kernel", "artifacts"])
                {
                    var candidate = Path.Combine(dir.FullName, folder, KernelAssembly.DefaultFileName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        return KernelHost.LinkedModule() is not null ? Path.Combine(AppContext.BaseDirectory, "kernel", KernelAssembly.DefaultFileName) : null;
    }

    /// <summary>
    /// Whether a machine can be made of the kernel at <paramref name="kernelPath"/>
    /// (<see cref="LinuxMachineOptions.KernelPath"/>): its saved assembly is there, or the process has the kernel linked
    /// into it.
    /// </summary>
    public static bool IsKernelThere(string kernelPath)
        => !KernelAssembly.IsWebAssembly(kernelPath) && File.Exists(KernelAssembly.GetPath(kernelPath)) || KernelHost.LinkedModule() is not null;

    /// <summary>The kernel, as it was given or found (<see cref="LinuxMachineOptions.KernelPath"/>).</summary>
    public string KernelPath { get; }

    public LinuxMachineState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>
    /// Raised when the state changes (on any thread). The last one, Stopped or Faulted, is raised before
    /// <see cref="Completion"/> completes, with <see cref="ExitResult"/> already there.
    /// </summary>
    public event EventHandler<LinuxMachineState>? StateChanged;

    /// <summary>Completes when the kernel exits, once <see cref="StateChanged"/> has said so.</summary>
    public Task<ExitResult> Completion => _completion.Task;

    /// <summary>How the kernel exited; null while it has not.</summary>
    public ExitResult? ExitResult
    {
        get { lock (_lock) return _exitResult; }
    }

    /// <summary>The kernel banner (linux_banner). Available once started.</summary>
    public string? Banner => _host.Banner;

    /// <summary>Where the start-up time went. Available once started.</summary>
    public BootTimings? Timings => _host.Timings;

    public LinuxMachineStatistics Statistics => new(_host.TaskSwitches, _host.TaskThreads, _host.Idles, _host.TasksStarted);

    /// <summary>What runs the guest's code, in a few words, for a log: "the guest CPU engine, x64 code" (or arm64). Known once the machine has started.</summary>
    public string GuestCodeRunner => _host.GuestCodeRunner;

    /// <summary>What the kernel's CPU engine counts, by the names its side gives them ("instructions", "blocks", ...: kernel/cpu).</summary>
    public IReadOnlyDictionary<string, long>? GuestCpuCounters => _host.GuestCpuCounters;

    /// <summary>What the kernel's CPU engine did, as its side words it for a log.</summary>
    public IReadOnlyList<string>? GuestCpuReport => _host.GuestCpuReport;

    /// <summary>
    /// The pages of the guest's memory that this process has written so far (page numbers, in pages of
    /// <see cref="Environment.SystemPageSize"/>, in order): for <see cref="SnapshotMemory.WrittenPages"/> of the
    /// snapshot that the machine was restored from, which has the next machine restored from it write them ahead of
    /// its guest. Null where the system does not tell (Linux tells).
    /// </summary>
    public int[]? GetWrittenMemoryPages() => _host.GetWrittenMemoryPages();

    /// <summary>The guest's CPUs: one unless the kernel is an SMP kernel (<see cref="LinuxMachineOptions.Cpus"/>).</summary>
    public int Cpus => _host.Cpus;

    /// <summary>The CPUs the kernel has brought up so far.</summary>
    public int CpusStarted => _host.CpusStarted;

    /// <summary>
    /// Starts the kernel: its saved assembly (<see cref="KernelAssembly"/>), or the precompiled image of it
    /// (<see cref="LinuxMachineOptions.Precompile"/>, building the image first when it is not cached). Completes once the
    /// kernel is running (it does not wait for a shell). Only building the precompiled image can be cancelled.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_state != LinuxMachineState.Created) throw new InvalidOperationException($"the machine is {_state}");
            _starting = StartCoreAsync(cancellationToken);
            return _starting;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        SetState(LinuxMachineState.Starting);
        StartTrace.Mark("machine: starting");
        Task<ExitResult> exited;
        try
        {
            string? assembly = await ChooseKernelAssemblyAsync(_kernelAssemblyPath, _precompile, _options, build: true, cancellationToken).ConfigureAwait(false);
            StartTrace.Mark("machine: kernel assembly chosen");
            // Task.Run would unwrap and wait for the inner task (the kernel's exit); StartNew waits only for the kernel's load and start
            exited = await Task.Factory.StartNew(() => _host.StartAsync(assembly), cancellationToken,
                TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Stop("start failed");
            Complete(new ExitResult(ExitResult.CodeFatal, ex.Message, ExitKind.Fatal, ex));
            throw;
        }

        if (_host.RestoredMounts.Count > 0)
        {
            var server = _host.FileServer;
            lock (_mountLock)
            {
                foreach (var export in _host.RestoredMounts)
                    _mounts.Add(new GuestMount(this, server, export, export.GuestPath!));
            }
        }
        lock (_lock)
        {
            if (_state == LinuxMachineState.Starting) _state = LinuxMachineState.Running;
        }
        Commands.OnStarted();
        StateChanged?.Invoke(this, LinuxMachineState.Running);
        if (_host.ManagedDevices is { } devices && _host.Vsock is { } vsock) _ = WatchManagedDevicesAsync(devices, vsock);
        _ = exited.ContinueWith(t => Complete(t.Result), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// The kernel that a machine of these options runs: its module, the saved assembly that it is of (null: the kernel
    /// is linked into the application), and whether a start takes the precompiled image of it. The module is the image's
    /// where a start will run that: what is loaded to open it is what the start takes.
    /// </summary>
    private static (WasmModule Module, string? SavedAssembly, bool Precompile) OpenKernel(string kernelPath, LinuxMachineOptions options)
    {
        bool smp = (options.Restore?.Cpus ?? options.Cpus) > 1;
        string saved = KernelAssembly.GetPath(kernelPath);
        // (a process that can load no assembly runs the kernel that is linked into it)
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            var linked = KernelHost.LinkedModule() ?? throw new PlatformNotSupportedException("this process can load no kernel (Native AOT), and none is linked into it");
            return (!smp ? linked : KernelHost.LinkedSmpModule()
                ?? throw new NotSupportedException("this application has its kernel linked in (Native AOT) and no SMP kernel beside it: it runs machines of one CPU"), null, false);
        }
        if (smp && KernelAssembly.GetSmpPath(kernelPath) is var smpAssembly && File.Exists(smpAssembly)) saved = smpAssembly;
        bool precompile = options.Precompile;
        if (precompile)
        {
            // (the saved assembly is asked about but not loaded: what it says is noted where the images are)
            KernelAssembly.Prime(saved, Path.Combine(KernelPrecompiler.CacheRoot(options.PrecompilerOptions), "kernels"));
            if (KernelPrecompiler.FindCached(saved, options.PrecompilerOptions) is { } image)
            {
                try
                {
                    return (KernelHost.OpenModule(image), saved, precompile);
                }
                catch (InvalidDataException ex)
                {
                    options.Log?.Invoke($"[host] the precompiled kernel cannot be used ({ex.Message}); running {saved}");
                    precompile = false;
                }
            }
        }
        return (KernelHost.OpenModule(saved), saved, precompile);
    }

    /// <summary>
    /// The assembly a machine of these options runs its kernel from: the kernel's saved one, or with
    /// <paramref name="precompile"/> the precompiled image of it, which is built first when it is not cached and
    /// <paramref name="build"/> says so. Null where the kernel is linked into the application, which the host finds itself.
    /// </summary>
    private static async Task<string?> ChooseKernelAssemblyAsync(string? saved, bool precompile, LinuxMachineOptions options, bool build, CancellationToken cancellationToken)
    {
        if (saved is null || !precompile) return saved;
        if (!build) return KernelPrecompiler.FindCached(saved, options.PrecompilerOptions) ?? saved;
        try
        {
            return await KernelPrecompiler.PrecompileAsync(saved, options.PrecompilerOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            options.Log?.Invoke($"[host] the kernel cannot be precompiled ({ex.Message}); running {saved}");
            return saved;
        }
    }

    /// <summary>
    /// Loads the kernel that a machine of these options will run, ahead of the machine's start and on other threads:
    /// its saved assembly, or with <see cref="LinuxMachineOptions.Precompile"/> the precompiled image of it when that is
    /// in the cache (it is not built here), is loaded. The first machine of the
    /// process with these options then starts with all of that done, a tenth of a second sooner in a new process.
    /// For a process that knows it will run a machine and has something else to do first; a machine that is
    /// disposed leaves its kernel for the next anyway, and nothing is loaded then. What cannot be loaded here is left
    /// to the machine's start to report.
    /// </summary>
    public static Task PreloadKernelAsync(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        return Task.Run(async () =>
        {
            try
            {
                if ((options.KernelPath ?? FindKernel()) is not { } path || !IsKernelThere(path)) return;
                var (module, saved, precompile) = OpenKernel(path, options);
                StartTrace.Mark("machine: kernel opened ahead");
                if (await ChooseKernelAssemblyAsync(saved, precompile, options, build: false, CancellationToken.None).ConfigureAwait(false) is { } assembly)
                    await KernelHost.PreloadAsync(module, assembly).ConfigureAwait(false);
                StartTrace.Mark("machine: kernel loaded ahead");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or WasmFormatException)
            {
            }
        });
    }

    /// <summary>
    /// Saves the running machine (<see cref="KernelHost.SnapshotAsync"/>): the kernel parks every task and the host
    /// copies the guest's memory and seals the disks at the point where all the guest's state is in memory. Without
    /// <see cref="SnapshotOptions.Stop"/> or <see cref="SnapshotOptions.Commit"/> the machine runs on, and its next write
    /// to a disk makes the snapshot unrestorable with that disk; with either, it stops after the snapshot
    /// (<see cref="LinuxMachineState.Stopped"/>). <see cref="KernelSnapshot.SaveAsync"/> writes it to a file, and
    /// <see cref="LinuxMachineOptions.Restore"/> resumes it in a new machine.
    /// </summary>
    /// <exception cref="InvalidOperationException">The machine is not running, or a snapshot is in progress.</exception>
    /// <exception cref="NotSupportedException">The machine cannot be in a snapshot (a graphics card, managed devices, or a kernel without kw_resume).</exception>
    /// <exception cref="SnapshotException">The snapshot failed (a disk that cannot be in one, a task that did not park, I/O in flight); the machine runs on.</exception>
    public Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State != LinuxMachineState.Running) throw new InvalidOperationException($"snapshot: the machine is {State}");
        return _host.SnapshotAsync(options, cancellationToken);
    }

    /// <summary>Stops the kernel and waits for it to end (the guest does not shut down cleanly).</summary>
    public async Task<ExitResult> StopAsync()
    {
        Task? starting;
        lock (_lock)
        {
            switch (_state)
            {
                case LinuxMachineState.Created:
                    _state = LinuxMachineState.Stopped;
                    starting = null;
                    break;
                case LinuxMachineState.Stopped or LinuxMachineState.Faulted:
                    return _completion.Task.Result;
                default:
                    starting = _starting;
                    break;
            }
        }

        if (starting is null)
        {
            Complete(new ExitResult(ExitResult.CodePowerOff, "stopped before start", ExitKind.Stopped));
            return await _completion.Task.ConfigureAwait(false);
        }

        SetState(LinuxMachineState.Stopping);
        try
        {
            await starting.ConfigureAwait(false);
        }
        catch
        {
            // A failed start is already reflected in Completion
        }
        _host.Stop("stopped by the host");
        return await _completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the machine if it runs and takes it apart: once its threads have unwound, its memory is freed and its
    /// compiled kernel is kept for the next machine of the process (<see cref="KernelHost.TearDownAsync"/>), so a
    /// process that runs machine after machine does not grow, and the next machine starts without loading the kernel.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_completion.Task.IsCompleted) await StopAsync().ConfigureAwait(false);
        // Handlers of host commands see Aborted; they hold nothing of the machine but their context
        await Commands.DrainAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await _host.TearDownAsync().ConfigureAwait(false);
        _host.Dispose();
        // A request still running fails with EIO; the kernel is gone anyway
        foreach (var d in _ownedDisks) d.Dispose();
    }

    /// <summary>The machine has been taken apart by <see cref="DisposeAsync"/>: its memory is freed and its kernel kept for the next machine.</summary>
    public bool IsTornDown => _host.IsTornDown;

    /// <summary>
    /// The compiled kernels of this process: loaded, taken again by a machine from one that was disposed, and kept for
    /// the next machine (<see cref="KernelHost.ReuseStatistics"/>).
    /// </summary>
    public static KernelReuseStatistics KernelReuse => KernelHost.ReuseStatistics;

    // ---- Guest programs ----

    /// <summary>The host's end of vsock (host CID 2, guest CID 3), or null when it is disabled.</summary>
    public VsockHost? Vsock => _host.Vsock;

    /// <summary>The host's end of kwshm, or null when it is disabled (<see cref="LinuxMachineOptions.EnableShm"/>).</summary>
    public ShmDevice? Shm => _host.Shm;

    /// <summary>Virtual evdev devices, or null unless <see cref="LinuxMachineOptions.EnableInput"/> was set.</summary>
    public VirtualInput? Input => _host.Input;

    /// <summary>The host's end of <c>/dev/fb0</c>, or null unless <see cref="LinuxMachineOptions.Framebuffer"/> was set.</summary>
    public VirtualFramebuffer? Framebuffer => _host.Framebuffer;

    /// <summary>
    /// The host's ends of the guest's serial ports (<see cref="LinuxMachineOptions.SerialPorts"/>): the port of
    /// index 0 is the guest's <c>/dev/ttyACM0</c>. Empty when the guest is offered none.
    /// </summary>
    public IReadOnlyList<VirtualSerialPort> SerialPorts => _host.SerialPorts;

    /// <summary>
    /// The ports of the USB host controller, to attach and detach devices while the machine runs, or null
    /// without <see cref="LinuxMachineOptions.UsbPorts"/>.
    /// </summary>
    public UsbController? Usb => _host.Usb;

    /// <summary>
    /// The host's end of the guest's Bluetooth adapter, where a controller is attached, or null unless
    /// <see cref="LinuxMachineOptions.EnableBluetooth"/> was set.
    /// </summary>
    public BluetoothHost? Bluetooth => _host.Bluetooth;

    /// <summary>
    /// What free page reporting gave back to the operating system so far, or null without it
    /// (<see cref="LinuxMachineOptions.FreePageReporting"/>).
    /// </summary>
    public FreePageReportingStatistics? FreePageReporting => _host.FreePageReporting;

    /// <summary>The virtio-gpu device, or null when the guest is offered none (<see cref="LinuxMachineOptions.Gpu"/>).</summary>
    public VirtioGpu? Gpu => _host.Gpu;

    /// <summary>
    /// The sound card's host side (its streams' state and counters), or null when the guest is offered none
    /// (<see cref="LinuxMachineOptions.Sound"/>).
    /// </summary>
    public SoundDevice? Sound => _host.Sound;

    /// <summary>
    /// The host's end of the guest's camera (its running stream and counters), or null when the machine has none
    /// (<see cref="LinuxMachineOptions.Camera"/>).
    /// </summary>
    public CameraDevice? Camera => _host.Camera;

    /// <summary>
    /// The guest's nodes served by this machine (<see cref="ManagedDeviceCollection.AddAsync(ManagedDeviceDefinition, CancellationToken)"/>
    /// adds one while it runs), or null without <see cref="LinuxMachineOptions.ManagedDevices"/>.
    /// </summary>
    public ManagedDeviceCollection? ManagedDevices => _host.ManagedDevices;

    /// <summary>
    /// Tells <see cref="ManagedDevices"/> when the guest's user space is up without its driver: the guest's kwtty
    /// server taking a connection means init has run, and built-in drivers bind during the initcalls before it, so a
    /// kernel whose rlcdev has not started by then has none. Nothing is tried once the driver has started.
    /// </summary>
    private async Task WatchManagedDevicesAsync(ManagedDeviceCollection devices, VsockHost vsock)
    {
        var ended = _completion.Task;
        try
        {
            if (await Task.WhenAny(vsock.Ready, devices.Ready, ended).ConfigureAwait(false) != vsock.Ready || !vsock.Ready.IsCompletedSuccessfully) return;
            while (!devices.Ready.IsCompleted && !ended.IsCompleted)
            {
                try
                {
                    var connection = await vsock.ConnectAsync(Kwtty.Port, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    connection.Close();
                    devices.UserSpaceStarted();
                    return;
                }
                catch (VsockException ex) when (ex.Code == "ECONNREFUSED")
                {
                    // Not listening yet: the guest boots
                    await Task.WhenAny(Task.Delay(100), devices.Ready, ended).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _options.Trace?.Invoke($"[host] managed devices: the guest's user space was not seen ({ex.Message})");
        }
    }

    internal bool KernelTcpRelayEnabled { get; }

    private VsockHost RequireVsock()
        => _host.Vsock ?? throw new InvalidOperationException("guest programs need the vsock device (LinuxMachineOptions.EnableVsock)");

    /// <summary>The machine's host commands (<see cref="LinuxMachineOptions.Commands"/>): add and remove them while it runs.</summary>
    public HostCommandTable Commands { get; }

    /// <summary>
    /// Starts <paramref name="file"/> (looked up in PATH unless it contains '/') in the guest on pipes, through the
    /// guest's kwtty server. Waits for the server while the guest boots (<see cref="GuestProcessOptions.ConnectTimeout"/>),
    /// and for the host commands the machine started with (<see cref="HostCommandTable.Ready"/>).
    /// </summary>
    /// <exception cref="GuestProcessException">The program could not be started (EREMOTE carries the guest's message).</exception>
    /// <exception cref="HostCommandException">The host commands the machine started with could not be put into the guest (thrown to the calls that waited for them).</exception>
    public Task<GuestProcess> SpawnAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        string[] argv = [.. args ?? []];
        options ??= new GuestProcessOptions();
        if (Commands.Ready.IsCompleted) return GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken);
        return WaitThenSpawnAsync();

        async Task<GuestProcess> WaitThenSpawnAsync()
        {
            await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
            return await GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="SpawnAsync"/> without waiting for the host commands (for the machine's own work in the guest).</summary>
    private Task<GuestProcess> SpawnCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions options, CancellationToken cancellationToken)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        return GuestProcess.StartAsync(RequireVsock(), file, [.. args ?? []], options, cancellationToken);
    }

    /// <summary>
    /// Connects to a TCP port on the guest's 127.0.0.1 over vsock, with no network device needed.
    /// See <see cref="LinuxMachineOptions.EnableKernelTcpRelay"/>.
    /// </summary>
    /// <exception cref="GuestProcessException">ECONNREFUSED if nothing listens there, ETIMEDOUT if the connection timed out.</exception>
    public async Task<GuestSocket> ConnectGuestAsync(int port, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        var connectTimeout = timeout ?? TimeSpan.FromSeconds(60);
        // The kernel listens before init brings loopback up. Let kwtty wait out the boot as usual.
        // Once a relay request is sent, even a lost reply may mean a TCP connection was made.
        if (KernelTcpRelayEnabled && Volatile.Read(ref vsock.TtyAnswered) != 0)
            return await KernelTcpRelay.ConnectAsync(vsock, port, connectTimeout, cancellationToken).ConfigureAwait(false);
        VsockConnection connection;
        Kwtty.FrameReader reader;
        Kwtty.OpenedInfo opened;
        try
        {
            (connection, reader, opened) = await Kwtty.OpenSessionAsync(vsock, Kwtty.EncodeConnect(port), connectTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (GuestProcessException ex) when (ex.Code == "EREMOTE" && ex.Message.IndexOf(':') is > 0 and var colon && ex.Message[..colon].All(char.IsAsciiLetterUpper))
        {
            // "ECONNREFUSED: connect to 127.0.0.1:80: ..."
            throw new GuestProcessException(ex.Message[..colon], ex.Message, ex);
        }
        if ((opened.Features & Kwtty.FeatureConnect) == 0)
        {
            connection.Reset();
            throw new GuestProcessException("EREMOTE", "kwtty: the guest does not support CONNECT");
        }
        return new GuestSocket(connection, reader.TakeRest());
    }

    /// <summary>
    /// Listens on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise; 0 picks
    /// a free port) and forwards each connection to the guest's 127.0.0.1:<paramref name="guestPort"/>.
    /// </summary>
    public PortForward ForwardPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        RequireVsock();
        return new PortForward(this, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    /// <summary>
    /// Listens for UDP on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise;
    /// 0 picks a free port) and forwards the datagrams to the guest's <paramref name="guestPort"/> on its network
    /// (10.0.2.15), from the gateway: it needs <see cref="LinuxMachineOptions.Network"/> to be a
    /// <see cref="Networking.NetStack"/> (see <see cref="Networking.UdpPortForward"/>).
    /// </summary>
    public Networking.UdpPortForward ForwardUdpPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        if (_options.Network is not Networking.NetStack stack)
            throw new InvalidOperationException("UDP is forwarded through the machine's NetStack, and it has none");
        return new Networking.UdpPortForward(stack, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    private readonly Lock _mountLock = new();
    private readonly List<GuestMount> _mounts = [];

    /// <summary>
    /// The file systems mounted in the guest: by <see cref="MountAsync(string, string, bool, CancellationToken)"/> and
    /// <see cref="MountAsync(ManagedFileSystem, string, bool, CancellationToken)"/>, and those a restore continued
    /// (<see cref="LinuxMachineOptions.RestoreMounts"/>).
    /// </summary>
    public IReadOnlyList<GuestMount> Mounts
    {
        get { lock (_mountLock) return [.. _mounts]; }
    }

    internal void Unmounted(GuestMount mount)
    {
        lock (_mountLock) _mounts.Remove(mount);
    }

    /// <summary>
    /// Mounts the host directory <paramref name="hostDirectory"/> at <paramref name="guestPath"/> in the guest (9P2000.L
    /// over vsock, served by this host; the guest's <c>kwbox 9p</c> mounts it, creating the directory if needed).
    /// Symlinks in it are shown as symlinks and never followed on the host. Waits for the guest while it boots.
    /// </summary>
    /// <exception cref="GuestMountException">The guest could not mount it (its message says why).</exception>
    public async Task<GuestMount> MountAsync(string hostDirectory, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        CheckGuestPath(guestPath);
        RequireVsock();
        return await MountCoreAsync(new HostDirectoryFileSystem(hostDirectory), guestPath, readOnly, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at <paramref name="guestPath"/> in the guest (9P2000.L over vsock, as a host
    /// directory is; the guest's <c>kwbox 9p</c> mounts it, creating the directory if needed): every lookup, listing,
    /// open, read, write and change a guest program makes below it is answered by <paramref name="fileSystem"/>
    /// (docs/managed-file-systems.md). Read-only answers every change with EROFS before the file system sees it. One
    /// file system may be mounted several times, in one machine or several. Waits for the guest while it boots.
    /// </summary>
    /// <remarks>
    /// A snapshot keeps the mount (when no request of it is in flight); a restore is given the file system again
    /// (<see cref="LinuxMachineOptions.RestoreMounts"/>).
    /// </remarks>
    /// <exception cref="GuestMountException">The guest could not mount it (its message says why).</exception>
    public async Task<GuestMount> MountAsync(ManagedFileSystem fileSystem, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        CheckGuestPath(guestPath);
        RequireVsock();
        return await MountCoreAsync(fileSystem, guestPath, readOnly, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckGuestPath(string guestPath)
    {
        ArgumentNullException.ThrowIfNull(guestPath);
        if (!guestPath.StartsWith('/') || guestPath.Contains('\0')) throw new ArgumentException($"bad guest path {guestPath}", nameof(guestPath));
    }

    private async Task<GuestMount> MountCoreAsync(ManagedFileSystem fileSystem, string guestPath, bool readOnly, CancellationToken cancellationToken)
    {
        var server = _host.FileServer;
        var export = server.Add(fileSystem, readOnly, guestPath);
        try
        {
            string[] args = readOnly ? ["9p", export.Name, guestPath, "ro"] : ["9p", export.Name, guestPath];
            var r = await ExecuteCoreAsync("/usr/bin/kwbox", args, new GuestProcessOptions { User = "root", Timeout = TimeSpan.FromSeconds(60) }, cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0)
            {
                // kw9p's last line is "kw9p: what: text (errno N)"
                string text = (r.StandardError.Length > 0 ? r.StandardError : r.StandardOutput).Trim().Split('\n')[^1];
                throw new GuestMountException($"mount {guestPath}: {text}");
            }
        }
        catch (Exception ex) when (ex is not GuestMountException)
        {
            server.Remove(export);
            throw new GuestMountException($"mount {guestPath}: {ex.Message}", ex);
        }
        catch
        {
            server.Remove(export);
            throw;
        }
        var mount = new GuestMount(this, server, export, guestPath);
        lock (_mountLock) _mounts.Add(mount);
        return mount;
    }

    /// <summary>Runs a guest program to completion and collects its output and exit status.</summary>
    /// <exception cref="TimeoutException">It ran longer than <see cref="GuestProcessOptions.Timeout"/> (it was killed).</exception>
    public Task<GuestExecResult> ExecuteAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(file, args, options, cancellationToken, waitForCommands: true);

    /// <summary><see cref="ExecuteAsync"/>; the machine's own work in the guest does not wait for the host commands.</summary>
    internal async Task<GuestExecResult> ExecuteCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions? options, CancellationToken cancellationToken, bool waitForCommands = false)
    {
        options ??= new GuestProcessOptions();
        await using var process = await (waitForCommands ? SpawnAsync(file, args, options, cancellationToken) : SpawnCoreAsync(file, args, options, cancellationToken)).ConfigureAwait(false);
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var copyOut = process.StandardOutput.CopyToAsync(stdout, cancellationToken);
        var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
        await using (process.StandardInput.ConfigureAwait(false))
        {
            if (!options.StandardInput.IsEmpty) await process.StandardInput.WriteAsync(options.StandardInput, cancellationToken).ConfigureAwait(false);
        }
        GuestExitStatus status;
        try
        {
            status = await process.Exited.WaitAsync(options.Timeout ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { await process.KillAsync("KILL", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            throw new TimeoutException($"{file} did not finish within {options.Timeout!.Value.TotalSeconds:F0} s (killed)");
        }
        await Task.WhenAll(copyOut, copyErr).ConfigureAwait(false);
        return new GuestExecResult(status, stdout.ToArray(), stderr.ToArray());
    }

    // ---- Console ----

    /// <summary>Types into the console. Enter is "\r".</summary>
    public void SendConsoleInput(string text) => _host.SendInput(text);

    /// <summary>Types raw bytes into the console.</summary>
    public void SendConsoleInput(ReadOnlySpan<byte> data) => _host.SendInput(data);

    /// <summary>Tells the guest that the console was resized.</summary>
    public void ResizeConsole(int columns, int rows) => _host.SetConsoleSize(columns, rows);

    /// <summary>The captured console output (at most <see cref="LinuxMachineOptions.ConsoleCaptureLimit"/> characters).</summary>
    public string ConsoleText
    {
        get { lock (_lock) return _console.ToString(); }
    }

    /// <summary>
    /// Waits until <paramref name="text"/> appears in the console output after the read position.
    /// Returns the output from the read position to the end of the match and moves the read position past the match.
    /// </summary>
    /// <exception cref="TimeoutException">The text did not appear in time.</exception>
    /// <exception cref="InvalidOperationException">The machine exited before the text appeared.</exception>
    public async Task<string> WaitForConsoleOutputAsync(string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (_options.ConsoleCaptureLimit <= 0) throw new InvalidOperationException("console capture is disabled (ConsoleCaptureLimit = 0)");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(timeout);

        long scanFrom = -1;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                long end = _consoleBase + _console.Length;
                long from = Math.Max(Math.Max(_readPosition, scanFrom), _consoleBase);
                int start = (int)(from - _consoleBase);
                int index = _console.ToString(start, _console.Length - start).IndexOf(text, StringComparison.Ordinal);
                if (index >= 0)
                {
                    int readStart = (int)(Math.Max(_readPosition, _consoleBase) - _consoleBase);
                    int matchEnd = start + index + text.Length;
                    _readPosition = _consoleBase + matchEnd;
                    return _console.ToString(readStart, matchEnd - readStart);
                }
                if (_completion.Task.IsCompleted)
                    throw new InvalidOperationException($"the machine exited ({_completion.Task.Result.Reason}) before \"{text}\" appeared on the console");
                scanFrom = Math.Max(_readPosition, end - text.Length + 1);
                changed = _consoleChanged.Task;
            }

            try
            {
                await changed.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"\"{text}\" did not appear on the console within {timeout.TotalSeconds:F0} s");
            }
        }
    }

    /// <summary>Moves the read position to the end of the output so far.</summary>
    public void SkipConsoleOutput()
    {
        lock (_lock) _readPosition = _consoleBase + _console.Length;
    }

    private void OnConsoleOutput(ReadOnlySpan<byte> data)
    {
        _options.ConsoleOutput?.Invoke(data);
        int limit = _options.ConsoleCaptureLimit;
        if (limit <= 0) return;

        TaskCompletionSource changed;
        lock (_lock)
        {
            int n = _decoder.GetCharCount(data, flush: false);
            Span<char> chars = n <= 512 ? stackalloc char[n] : new char[n];
            _decoder.GetChars(data, chars, flush: false);
            _console.Append(chars);
            if (_console.Length > limit)
            {
                int drop = _console.Length - limit;
                _console.Remove(0, drop);
                _consoleBase += drop;
            }
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    // ---- State ----

    private void Complete(ExitResult result)
    {
        var state = result.Kind is ExitKind.Halt or ExitKind.Stopped ? LinuxMachineState.Stopped : LinuxMachineState.Faulted;
        TaskCompletionSource changed;
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _state = state;
            _exitResult = result;
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Commands.Shutdown();
        // Whoever waits for the end has been told of it by then: a continuation of Completion runs on another
        // thread, and read the states said so far before this one was among them. (A handler that throws does not
        // keep the others from learning of the end: the exception is this caller's, as before.)
        try
        {
            StateChanged?.Invoke(this, state);
        }
        finally
        {
            _completion.TrySetResult(result);
            changed.TrySetResult(); // wake console waiters so that they see the exit
        }
    }

    private void SetState(LinuxMachineState state)
    {
        lock (_lock)
        {
            if (_state is LinuxMachineState.Stopped or LinuxMachineState.Faulted) return;
            _state = state;
        }
        StateChanged?.Invoke(this, state);
    }
}
