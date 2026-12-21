using System.Diagnostics;
using System.Runtime.InteropServices;
using Rulidot;
using Rulidot.Devices;

namespace Rulidroid;

// The desktop, disposable tests and boot probes all select the same Android guest.
internal sealed record AndroidLauncher(string Mode, string? App, string? Renderer, bool Adb,
    bool Persistent, bool Snapshot, bool Check)
{
    public const string Usage = """
        dotnet run --project src/Rulidroid -c Release -- [options]
          --live (default) | --live-test | --binder | --zygote | --system-server | --boot
          --counter | --gles | --network | --https | --webview | --chromium
          --adb                    Enable the authenticated localhost bridge
          --gpu | --gpu-canvas | --virgl
          --persist                Keep the user disk, discard any suspended session
          --snapshot               Keep the disk and suspend on close (except VirGL)
          --drop-apk               Test an APK drop with --live-test and persistent storage
          --check                  Validate the kernel, guest and images without booting
        """;

    public bool Live => Mode is "--live" or "--live-test";
    public bool Test => Mode == "--live-test";
    public bool Browser => App is "--webview" or "--chromium";
    public bool Network => Browser || App is "--network" or "--https";

    public static AndroidLauncher Parse(string[] args)
    {
        string? mode = null, app = null, renderer = null;
        bool adb = false, persist = false, snapshot = false, check = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--api37": break;
                case "--live" or "--live-test" or "--binder" or "--zygote" or "--system-server" or "--boot":
                    mode = Select(mode, arg); break;
                case "--network" or "--counter" or "--gles" or "--https" or "--webview" or "--chromium" or "--drop-apk":
                    app = Select(app, arg); break;
                case "--gpu" or "--gpu-canvas" or "--virgl":
                    renderer = Select(renderer, arg); break;
                case "--adb": adb = true; break;
                case "--persist": persist = true; break;
                case "--snapshot": snapshot = true; break;
                case "--check": check = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'. See --help.");
            }
        }
        var request = new AndroidLauncher(mode ?? "--live", app, renderer, adb, persist || snapshot, snapshot, check);
        if (!request.Live && (app != null || renderer != null || adb || request.Persistent))
            throw new ArgumentException($"{mode} cannot use desktop options.");
        if (app == "--drop-apk" && !(request.Test && request.Persistent))
            throw new ArgumentException("--drop-apk requires --live-test and --persist or --snapshot.");
        if (renderer == "--virgl" && snapshot)
            throw new ArgumentException("VirGL cannot restore 3D resources. Use --persist without --snapshot.");
        return request;

        static string Select(string? current, string value) => current == null ? value :
            throw new ArgumentException($"Cannot combine {current} and {value}.");
    }

    // Return an exit code for non-window commands. Stay on the STA thread for Avalonia.
    public int? Prepare()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Rulidot.Kernel.Cpu.dll")))
            throw new IOException("An incompatible CPU is beside Rulidroid. Clean the project and rebuild with the default settings.");
        var assets = AndroidAssets.Resolve(this);
        assets.Verify(this);
        Console.WriteLine($"{AndroidTarget.Current.Name} · {assets.SystemImage}");
        if (Check)
        {
            Console.WriteLine($"Verified kernel and guest at {assets.Guest}");
            return 0;
        }
        Environment.SetEnvironmentVariable("RULIDOT_KERNEL", assets.Kernel);
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RULIDOT_HYPERVISOR")))
            Environment.SetEnvironmentVariable("RULIDOT_HYPERVISOR", "auto");

        if (!Live) return ProbeAsync(assets).GetAwaiter().GetResult();
        var captures = Test ? assets.CreateCaptureDirectory() : null;
        string? key = Adb ? PrepareAdb(assets) : null;
        foreach (var (name, value) in SessionEnvironment(assets, captures, key))
            Environment.SetEnvironmentVariable("RULIDOT_ANDROID_" + name, value);
        if (assets.CanvasBenchmark) Environment.SetEnvironmentVariable("RULIDOT_ANDROID_BENCHMARK", "1");
        if (!Test) return null;

        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = assets.Root };
        foreach (var arg in new[] { "run", "--project", "tests/Rulidot.Desktop.Avalonia.Test", "-c", "Release",
            "-p:RulidotExternalKernel=true", "-p:RulidotKernelCpuBeside=false", "--", "-class",
            "Rulidot.Desktop.Avalonia.Test.AndroidLiveTests" })
            start.ArgumentList.Add(arg);
        return Run(start);
    }

    // AndroidSession and the headless test runner consume the same environment.
    // Always clear unselected modes, including inherited disk and ADB settings.
    internal Dictionary<string, string?> SessionEnvironment(AndroidAssets assets, string? captures, string? key)
    {
        if (Test != (captures != null)) throw new ArgumentException("Tests require a disposable capture directory.");
        var target = AndroidTarget.Current;
        return new()
        {
            ["API"] = target.Api, ["IMAGE_DIR"] = Path.GetDirectoryName(assets.SystemImage),
            ["WAYDROID_DIR"] = assets.Vendor, ["DEMO_DIR"] = assets.Guest,
            ["LIVE_TEST"] = captures, ["DROP_TEST"] = Flag(App == "--drop-apk"),
            ["ADB_KEY"] = key, ["ADB_TEST"] = Flag(Test && Adb && App == null),
            ["DATA"] = Persistent ? Path.Combine(captures ?? Path.Combine(assets.Output, "userdata"), $"android{target.Release}.img") : null,
            ["SNAPSHOT"] = Flag(Snapshot), ["GPU"] = Flag(Renderer is "--gpu" or "--gpu-canvas"),
            ["CANVAS"] = Flag(Renderer == "--gpu-canvas"), ["VIRGL"] = Flag(Renderer == "--virgl"),
            ["COUNTER"] = Flag(App == "--counter"), ["GLES"] = Flag(App == "--gles"),
            ["NETWORK"] = Flag(Network), ["HTTPS"] = Flag(App == "--https"),
            ["WEBVIEW"] = Flag(App == "--webview"), ["CHROMIUM"] = Flag(App == "--chromium")
        };

        static string? Flag(bool enabled) => enabled ? "1" : null;
    }

    private string PrepareAdb(AndroidAssets assets)
    {
        var port = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_PORT");
        AndroidSession.AdbPort(port);
        if (Test && string.IsNullOrEmpty(port)) Environment.SetEnvironmentVariable("RULIDOT_ANDROID_ADB_PORT", "0");
        var home = Environment.GetEnvironmentVariable("ANDROID_USER_HOME");
        if (string.IsNullOrEmpty(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android");
        var keyOverride = Environment.GetEnvironmentVariable("RULIDOT_ANDROID_ADB_KEY");
        var key = string.IsNullOrEmpty(keyOverride) ? Path.Combine(home, "adbkey.pub") : keyOverride;
        string tool = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        var adb = Environment.GetEnvironmentVariable("RULIDOT_ADB");
        if (string.IsNullOrEmpty(adb))
        {
            adb = new[] { Environment.GetEnvironmentVariable("ANDROID_HOME"), Path.Combine(assets.Root, "artifacts", "android", "sdk") }
                .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.Combine(p!, "platform-tools", tool))
                .FirstOrDefault(File.Exists) ?? tool;
        }
        Environment.SetEnvironmentVariable("RULIDOT_ADB", adb);
        if (string.IsNullOrEmpty(keyOverride) && !File.Exists(key) && Run(new ProcessStartInfo(adb, "start-server")) != 0)
            throw new IOException("Cannot start adb. Install SDK Platform-Tools or set RULIDOT_ANDROID_ADB_KEY.");
        AndroidSession.AdbPublicKey(File.ReadAllText(key));
        return Path.GetFullPath(key);
    }

    private static int Run(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {start.FileName}.");
        process.WaitForExit();
        return process.ExitCode;
    }

    private async Task<int> ProbeAsync(AndroidAssets assets)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = Mode switch { "--boot" => 3072, "--system-server" => 2048, _ => 1536 },
            Gpu = Mode == "--boot" ? new VirtioGpuOptions { Virgl = VirglMode.Off } : null,
            CommandLine = "console=hvc0 rdinit=/init kw.root=base",
            DistroImage = assets.SystemImage,
            Log = Console.WriteLine
        });
        await machine.StartAsync(token);
        await machine.MountAsync(assets.Guest, "/demo", true, token);
        if (Mode == "--boot")
        {
            await machine.MountAsync(assets.Vendor, "/vendor-sdk", true, token);
            await machine.MountAsync(assets.CreateCaptureDirectory(), "/frames", false, token);
        }
        await using var probe = await machine.SpawnAsync("/bin/sh", [AndroidTarget.Current.GuestScript(false), Mode],
            new GuestProcessOptions { WorkingDirectory = "/" }, token);
        probe.StandardInput.Close();
        await Task.WhenAll(probe.StandardOutput.CopyToAsync(Console.OpenStandardOutput(), token),
            probe.StandardError.CopyToAsync(Console.OpenStandardError(), token));
        return (await probe.Exited.WaitAsync(token)).ShellExitCode;
    }
}
