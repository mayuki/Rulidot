using System.Diagnostics;
using Rulidot.Devices;

namespace Rulidroid;

// Discovery must stay cheap and passive in the device manager. Loading a
// renderer starts a process-wide GL thread and is reserved for explicit use.
internal sealed record VirglSetup(string Root, string Rid, string? Library)
{
    internal const string Unsupported = "VirGL requires Apple silicon or Windows x64/ARM64. Choose GPU composition or Software.";
    internal static VirglSetup? Discover(string root) => VirtioGpu.RendererRuntimeIdentifier is { } rid
        ? new(root, rid, VirtioGpu.FindRenderer()) : null;

    internal bool Installed => Library != null;
    internal bool Build => Rid == "osx-arm64";
    internal string Description => Installed ? "Local renderer found. OpenGL will be checked on startup." :
        Build ? "Downloads and builds virglrenderer. Requires Xcode Command Line Tools and Python 3." :
        $"Downloads virglrenderer and its dependencies from MSYS2 for {Rid}.";
    internal string Script => Build ? "eng/build-virglrenderer-macos.sh" : "eng/fetch-virglrenderer.ps1";

    internal static void Check(Action<string> log)
    {
        if (VirtioGpu.RendererRuntimeIdentifier is not { } rid) throw new InvalidOperationException(Unsupported);
        if (VirtioGpu.FindRenderer() is not { } library)
            throw new IOException($"Missing virglrenderer for {rid}. Run --setup --virgl " +
                "or set RULIDOT_VIRGLRENDERER to the directory containing the native library.");
        log($"VirGL library: {library}");
        log($"VirGL host: {VirtioGpu.ProbeRenderer(log)}");
    }

    internal ProcessStartInfo Command(string staging)
    {
        string script = Path.GetFullPath(Script, Root);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Build)
        {
            start.FileName = "/bin/bash";
            start.ArgumentList.Add(script);
        }
        else
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", script, "-Rids", Rid, "-OutputRoot" })
                start.ArgumentList.Add(argument);
            start.Environment["TEMP"] = start.Environment["TMP"] = staging;
        }
        start.ArgumentList.Add(staging);
        return start;
    }

    internal async Task InstallAsync(CancellationToken token)
    {
        if (Installed) return;
        token.ThrowIfCancellationRequested();
        string root = Path.Combine(Root, "artifacts", "virglrenderer");
        Directory.CreateDirectory(root);
        await using var lease = await AndroidImageCache.LockAsync(Path.Combine(root, Rid + ".lock"), token);
        string destination = Path.Combine(root, Rid);
        if (VirtioGpu.FindRenderer(destination) != null) return;
        string staging = Directory.CreateDirectory(Path.Combine(root, ".setup-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Console.WriteLine($"VirGL setup: {Script} ({Rid})");
            await RunAsync(Command(staging), token);
            token.ThrowIfCancellationRequested();
            string folder = Path.Combine(staging, Rid);
            string library = VirtioGpu.FindRenderer(folder)
                ?? throw new IOException($"{Script} completed without producing virglrenderer for {Rid}.");
            if (!Directory.Exists(destination))
            {
                Directory.Move(folder, destination);
                return;
            }
            // Publish the entry point last. A cancelled build or a failed
            // dependency download must never look like a ready renderer.
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (file == library) continue;
                string target = Path.Combine(destination, Path.GetRelativePath(folder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file, target, overwrite: true);
            }
            File.Move(library, Path.Combine(destination, Path.GetFileName(library)));
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    private async Task RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        using var process = Process.Start(start) ?? throw new IOException($"Could not run {Script}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, errors);
            throw;
        }
        string log = (await output + "\n" + await errors).Trim();
        if (process.ExitCode == 0) return;
        Console.Error.WriteLine(log);
        if (log.Length > 800) log = log[^800..];
        throw new IOException($"VirGL setup failed in {Script} (exit {process.ExitCode}). {Description}\n{log}");
    }
}
