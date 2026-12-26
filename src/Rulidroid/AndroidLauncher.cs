using System.Diagnostics;
using System.Runtime.InteropServices;
using Rulidot;
using Rulidot.Devices;

namespace Rulidroid;

internal sealed record AndroidSetupPlan(AndroidImage[] Pending, Action Configure,
    WebComponents Selection = WebComponents.None, Func<WebComponents, AndroidSetupPlan>? Choose = null,
    VirglSetup? Virgl = null, Action? ConfigureWithVirgl = null)
{
    internal bool NeedsSetup => Pending.Length != 0 || Choose != null || Virgl is { Installed: false };
}

// The desktop, disposable tests and boot probes all select the same Android guest.
internal sealed record AndroidLauncher(string Mode, string? App, string? Renderer, bool Adb,
    bool Persistent, bool Snapshot, bool Check, bool Setup, bool AcceptSdkLicense, bool Components, bool NoWebView)
{
    public static string Usage => $"""
        dotnet run --project src/Rulidroid -c Release -- [options]
          --live (default) | --live-test | --binder | --zygote | --system-server | --boot
          --counter | --gles | --network | --https | --webview | --chromium
          --host-loopback[=PORT,...] Enable networking and map 10.0.2.2 to the host's
                                     127.0.0.1 (TCP/UDP, all ports if omitted)
          --adb                    Enable the authenticated localhost bridge
          --gpu                    Compose compatible display layers on the host
          --gpu-canvas             Add GPU Canvas masks on Windows (ANGLE) or macOS (Metal)
          --virgl                  Run guest OpenGL ES on the host GPU
          --persist                Keep the user disk, discard any suspended session
          --snapshot               Keep the disk and suspend on close
          --drop-apk               Test an APK drop with --live-test and persistent storage
          --setup                  Prepare images without booting. Add --virgl to set up host 3D
          --components             Choose WebView, Chromium and optional VirGL in desktop setup
          --no-webview             Use the stock SDK provider, skip Chromium downloads
          --accept-sdk-license     Accept https://developer.android.com/studio/terms for this download
          --check                  Verify local files offline. Add --gpu-canvas or --virgl to test the GPU

        Virtual devices
          --devices                Open the device manager
          --device NAME            Launch a named device with its saved settings
          --cold-boot              Skip resume once, keep the user disk
          device list | device show NAME
          device create NAME [settings] | device edit NAME [settings]
          device copy NAME NEW_NAME    Copy settings only
          device reset NAME --yes      Erase apps, data and snapshots
          device delete NAME --yes     Erase the device and its data

        Settings for create and edit
          --memory=MiB ({AndroidDevice.MemoryRange}, default {AndroidDevice.MinMemoryMiB})   --persist | --snapshot
          --software | --gpu | --gpu-canvas | --virgl
          --offline | --network | --host-loopback[=PORT,...]
          --no-adb | --adb (automatic port) | --adb-port=PORT
        """;

    public bool Live => Mode is "--live" or "--live-test";
    public bool Desktop => Mode == "--live" && !Setup && !Check;
    public bool Test => Mode == "--live-test";
    public bool Browser => App is "--webview" or "--chromium";
    public string? HostLoopback { get; private init; }
    public AndroidDevice? Device { get; private init; }
    public bool ColdBoot { get; private init; }
    public bool Network => Device?.Network == true || HostLoopback != null || Browser || App is "--network" or "--https";
    public bool AdbTest => Test && Adb && App is null or "--network";

    public static AndroidLauncher Parse(string[] args, AndroidDevices? devices = null)
    {
        string? mode = null, app = null, renderer = null, loopback = null;
        string? name = null;
        bool coldBoot = false;
        bool adb = false, persist = false, snapshot = false, check = false, setup = false, accept = false;
        bool components = false, noWebView = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--api37": break;
                case "--device":
                    if (name != null || ++i == args.Length) throw new ArgumentException("Specify --device NAME once.");
                    name = args[i];
                    break;
                case "--cold-boot": coldBoot = true; break;
                case "--live" or "--live-test" or "--binder" or "--zygote" or "--system-server" or "--boot":
                    mode = Select(mode, arg); break;
                case "--network" or "--counter" or "--gles" or "--https" or "--webview" or "--chromium" or "--drop-apk":
                    app = Select(app, arg); break;
                case "--gpu" or "--gpu-canvas" or "--virgl":
                    renderer = Select(renderer, arg); break;
                case "--adb": adb = true; break;
                case "--host-loopback":
                case var _ when arg.StartsWith("--host-loopback=", StringComparison.Ordinal):
                    if (loopback != null) throw new ArgumentException("Specify --host-loopback once. Separate ports with commas.");
                    loopback = arg == "--host-loopback" ? "*" : arg["--host-loopback=".Length..];
                    AndroidSession.NetworkOptions(loopback);
                    break;
                case "--persist": persist = true; break;
                case "--snapshot": snapshot = true; break;
                case "--check": check = true; break;
                case "--setup": setup = true; break;
                case "--components": components = true; break;
                case "--no-webview": noWebView = true; break;
                case "--accept-sdk-license": accept = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'. See --help.");
            }
        }
        AndroidDevice? device = name == null ? null : (devices ?? AndroidDevices.Current()).Load(name);
        if (device != null)
        {
            renderer ??= device.Renderer;
            adb |= device.AdbPort != null;
            if (app != "--network") loopback ??= device.HostLoopback;
            if (!persist) snapshot |= device.Snapshot;
        }
        var request = new AndroidLauncher(mode ?? "--live", app, renderer, adb, device != null || persist || snapshot,
            snapshot, check, setup, accept, components, noWebView)
            { HostLoopback = loopback, Device = device, ColdBoot = coldBoot };
        if (coldBoot && (!request.Desktop || !request.Persistent))
            throw new ArgumentException("--cold-boot needs --device, --snapshot or --persist on the desktop.");
        if (components && (!request.Desktop || request.Browser || noWebView))
            throw new ArgumentException("--components opens the desktop chooser. Omit --webview, --chromium and --no-webview.");
        if (noWebView && (!request.Live || request.Browser))
            throw new ArgumentException("--no-webview requires a desktop mode without a browser demo.");
        if (check && (setup || accept))
            throw new ArgumentException("--check is offline. Use --setup separately to download images.");
        if (!request.Live && (app != null || renderer != null || adb || request.Persistent || loopback != null))
            throw new ArgumentException($"{mode} cannot use desktop options.");
        if (app == "--drop-apk" && !(request.Test && request.Persistent))
            throw new ArgumentException("--drop-apk requires --live-test and --persist or --snapshot.");
        return request;

        static string Select(string? current, string value) => current == null ? value :
            throw new ArgumentException($"Cannot combine {current} and {value}.");
    }

    private AndroidAssets ResolveAssets()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Rulidot.Kernel.Cpu.dll")))
            throw new IOException("An incompatible CPU is beside Rulidroid. Clean the project and rebuild with the default settings.");
        var assets = AndroidAssets.Resolve(this);
        assets.VerifyBundle(this);
        return assets;
    }

    internal WebComponents SelectComponents(WebComponents? saved) => App switch
    {
        "--chromium" => WebComponents.Chromium,
        "--webview" => WebComponents.WebView,
        _ when !Live || NoWebView => WebComponents.None,
        _ => saved ?? (Desktop || Setup ? WebComponents.WebView : WebComponents.None)
    };

    public Task<AndroidSetupPlan> PlanAsync(CancellationToken token) => PlanAsync(ResolveAssets(), token);

    internal async Task<AndroidSetupPlan> PlanAsync(AndroidAssets assets, CancellationToken token)
    {
        var saved = assets.ReadComponents();
        bool choose = Components || (saved == null && !Browser && !NoWebView && !AcceptSdkLicense && !assets.CanvasBenchmark);
        // A profile or an existing user disk can have suspended graphics state.
        // Only offer a one-run switch on an unconfigured, temporary desktop.
        bool optional = choose && Desktop && Renderer == null && !Persistent && !assets.CanvasBenchmark;
        var virgl = optional || Renderer == "--virgl" ? VirglSetup.Discover(assets.Root) : null;
        if (Renderer == "--virgl" && virgl == null) throw new InvalidOperationException(VirglSetup.Unsupported);
        var selection = assets.CanvasBenchmark ? WebComponents.None : SelectComponents(saved);
        var candidates = assets.RequiredImages(this, choose ? WebComponents.Chromium : selection);
        var missing = await AndroidImageCache.FindMissingAsync(candidates, false, token);
        return Plan(selection);

        // Recompute the approved subset without rehashing gigabytes on a checkbox change.
        AndroidSetupPlan Plan(WebComponents web)
        {
            var pending = assets.RequiredImages(this, web).Intersect(missing).ToArray();
            void Configure(AndroidLauncher launcher)
            {
                if (launcher.Renderer != Renderer) assets.VerifyGuest(launcher);
                launcher.ConfigureSession(assets, web);
                if (choose) assets.SaveComponents(web);
            }
            return new(pending, () => Configure(this), web, choose ? Plan : null, virgl,
                optional && virgl != null ? () => Configure(this with { Renderer = "--virgl" }) : null);
        }
    }

    public int RunCommand()
    {
        var assets = ResolveAssets();
        var web = assets.CanvasBenchmark ? WebComponents.None : SelectComponents(Live ? assets.ReadComponents() : null);
        if (Check && Renderer == "--virgl") VirglSetup.Check(Console.WriteLine);
        if (Check && Renderer == "--gpu-canvas") CanvasRasterizer.Check();
        Prepare(assets, web);
        if (Check || Setup)
        {
            if (web != WebComponents.None) assets.VerifyWebSupport();
            if (Setup && Live) assets.SaveComponents(web);
            Console.WriteLine($"{AndroidTarget.Current.Name} · {assets.SystemImage}");
            if (Live || Mode == "--boot") Console.WriteLine($"Vendor image at {assets.Vendor}");
            if (web != WebComponents.None) Console.WriteLine($"Verified System WebView at {assets.WebView.FilePath}");
            if (web == WebComponents.Chromium) Console.WriteLine($"Verified Chromium at {assets.Browser.FilePath}");
            Console.WriteLine($"Verified kernel and guest at {assets.Guest}");
            return 0;
        }
        ConfigureSession(assets, web);
        if (!Live) return ProbeAsync(assets).GetAwaiter().GetResult();

        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = assets.Root };
        foreach (var arg in new[] { "run", "--project", "tests/Rulidot.Desktop.Avalonia.Test", "-c", "Release",
            "-p:RulidotExternalKernel=true", "-p:RulidotKernelCpuBeside=false", "--", "-class",
            "Rulidot.Desktop.Avalonia.Test.AndroidLiveTests" })
            start.ArgumentList.Add(arg);
        return Run(start);
    }

    private void ConfigureSession(AndroidAssets assets, WebComponents web)
    {
        Console.WriteLine($"{AndroidTarget.Current.Name} · {assets.SystemImage}");
        Environment.SetEnvironmentVariable("RULIDOT_KERNEL", assets.Kernel);
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            SetDefault("RULIDOT_HYPERVISOR", "auto");
            SetDefault("RULIDOT_HYPERVISOR_MODE", "efficiency");
            // Keep short syscall loops in the JIT and return longer Android code to HVF.
            SetDefault("RULIDOT_CPU_HVF_STRETCH", "256");
        }

        if (!Live) return;
        if (web != WebComponents.None) assets.VerifyWebSupport();
        var captures = Test ? assets.CreateCaptureDirectory() : null;
        if (Device != null && Adb)
            Environment.SetEnvironmentVariable("RULIDOT_ANDROID_ADB_PORT", Test ? "0" : (Device.AdbPort ?? 0).ToString());
        string? key = Adb ? PrepareAdb(assets) : null;
        foreach (var (name, value) in SessionEnvironment(assets, captures, key, web))
            Environment.SetEnvironmentVariable("RULIDOT_ANDROID_" + name, value);
        if (assets.CanvasBenchmark) Environment.SetEnvironmentVariable("RULIDOT_ANDROID_BENCHMARK", "1");

        static void SetDefault(string name, string value)
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private void Prepare(AndroidAssets assets, WebComponents web)
    {
        var virgl = Setup && Renderer == "--virgl" ? VirglSetup.Discover(assets.Root)
            ?? throw new InvalidOperationException(VirglSetup.Unsupported) : null;
        using var http = AndroidImageCache.CreateClient();
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stop.Cancel();
        }

        bool Confirm(AndroidImageSource[] downloads)
        {
            // A blocking console read cannot observe the transfer token. Keep
            // normal Ctrl+C behavior at the prompt before any files are opened.
            Console.CancelKeyPress -= Cancel;
            try { return ConfirmDownloads(downloads, Console.IsInputRedirected ? null : Console.In, Console.Out); }
            finally { Console.CancelKeyPress += Cancel; }
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            var cache = new AndroidImageCache(http, Console.WriteLine);
            cache.PrepareAsync(assets.RequiredImages(this, web), Check, Confirm, stop.Token).GetAwaiter().GetResult();
            if (virgl != null)
            {
                virgl.InstallAsync(stop.Token).GetAwaiter().GetResult();
                VirglSetup.Check(Console.WriteLine);
            }
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException(stop.IsCancellationRequested ? "Setup cancelled." : "Setup timed out.", ex);
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    internal bool ConfirmDownloads(AndroidImageSource[] downloads, TextReader? input, TextWriter output)
    {
        output.WriteLine("Rulidroid needs the following downloads for this guest.");
        foreach (var source in downloads)
            output.WriteLine($"  {source.Url} ({source.ArchiveSize / 1048576.0:F1} MiB)");
        var terms = AndroidImageCache.SdkTerms(downloads);
        if (terms != null)
        {
            output.WriteLine($"Review the Android SDK License Agreement at {terms}");
            if (AcceptSdkLicense) return true;
            if (input == null)
                throw new IOException("Run --setup interactively to review the SDK terms. For unattended setup, " +
                    "use --setup --accept-sdk-license only if you agree to them.");
            output.Write("Do you accept the Android SDK License Agreement and want to download these files? [y/N] ");
        }
        else
        {
            if (Setup) return true;
            if (input == null) throw new IOException("Run with --setup and the same app options to download the missing files.");
            output.Write("Download the missing files? [y/N] ");
        }
        output.Flush();
        return input.ReadLine()?.Trim().ToLowerInvariant() is "yes" or "y";
    }

    // AndroidSession and the headless test runner consume the same environment.
    // Always clear unselected modes, including inherited disk and ADB settings.
    internal Dictionary<string, string?> SessionEnvironment(AndroidAssets assets, string? captures, string? key,
        WebComponents web = WebComponents.None)
    {
        if (Test != (captures != null)) throw new ArgumentException("Tests require a disposable capture directory.");
        var target = AndroidTarget.Current;
        // Even a named device's live tests must never boot its real disk.
        var named = Test ? null : Device;
        string? disk = named != null ? new AndroidDevices(assets.Output).Disk(named.Name) :
            Persistent ? Path.Combine(captures ?? Path.Combine(assets.Output, "userdata"), $"android{target.Release}.img") : null;
        return new()
        {
            ["API"] = target.Api, ["IMAGE_DIR"] = Path.GetDirectoryName(assets.SystemImage),
            ["WAYDROID_DIR"] = assets.Vendor, ["DEMO_DIR"] = assets.Guest,
            ["WEBVIEW_DIR"] = web != WebComponents.None ? Path.GetDirectoryName(assets.WebView.FilePath) : null,
            ["CHROMIUM_DIR"] = web == WebComponents.Chromium ? Path.GetDirectoryName(assets.Browser.FilePath) : null,
            ["LIVE_TEST"] = captures, ["DROP_TEST"] = Flag(App == "--drop-apk"),
            ["ADB_KEY"] = key, ["ADB_TEST"] = Flag(AdbTest),
            ["DATA"] = disk, ["DEVICE"] = named?.Name, ["DEVICE_REVISION"] = named?.Revision.ToString("N"),
            ["MEMORY_MIB"] = Device?.MemoryMiB.ToString(), ["COLD_BOOT"] = Flag(ColdBoot),
            ["SNAPSHOT"] = Flag(Snapshot), ["GPU"] = Flag(Renderer is "--gpu" or "--gpu-canvas"),
            ["CANVAS"] = Flag(Renderer == "--gpu-canvas"), ["VIRGL"] = Flag(Renderer == "--virgl"),
            ["COUNTER"] = Flag(App == "--counter"), ["GLES"] = Flag(App == "--gles"),
            ["NETWORK"] = Flag(Network), ["HOST_LOOPBACK"] = HostLoopback, ["HTTPS"] = Flag(App == "--https"),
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
            // Standalone app_process instances reserve nearly 2 GiB for ART's
            // LinearAlloc with UFFD GC. Only the lazy Zygote probe skips them.
            MemoryMiB = Mode == "--zygote" ? 1536 : 3072,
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
