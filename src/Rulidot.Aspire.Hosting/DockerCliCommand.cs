using System.Diagnostics;
using System.Runtime.InteropServices;
using Aspire.Hosting;

namespace Rulidot.Aspire.Hosting;

/// <summary>The <c>docker</c> DCP runs: Rulidot's (src/Rulidot.Containers.DockerCli), as the package lays it.</summary>
internal sealed record DockerCliCommand(string Directory, string FilePath, bool IsFrameworkDependent)
{
    /// <summary>Where the package's build targets lay it, under the AppHost's directory.</summary>
    public static readonly string DefaultDirectory = Path.Combine("rulidot", "bin");

    public static string FileName => OperatingSystem.IsWindows() ? "docker.exe" : "docker";

    public static DockerCliCommand Find(string? directory)
    {
        directory = Path.GetFullPath(directory ?? Path.Combine(AppContext.BaseDirectory, DefaultDirectory));
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            throw new DistributedApplicationException(
                $"Rulidot's docker command is not at {path}. The Rulidot.Aspire.Hosting package lays it there when the AppHost is built " +
                "(unless RulidotDockerCli=false); rebuild the AppHost, or set the DockerCliDirectory option (Rulidot:Containers:DockerCliDirectory).");
        }
        if (!OperatingSystem.IsWindows())
        {
            // A file extracted or copied without its mode
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(path, mode | execute);
        }
        return new(directory, path, File.Exists(Path.Combine(directory, "docker.dll")));
    }

    /// <summary>
    /// The .NET a framework-dependent <c>docker</c> runs on, when nothing tells its apphost: the one this process runs
    /// on (a .NET installed in a place of its own, as <c>dotnet-install</c> does); null when it is found anyway.
    /// </summary>
    public string? DotNetRoot()
    {
        if (!IsFrameworkDependent || Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 }) return null;
        // <root>/shared/Microsoft.NETCore.App/<version>/
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (runtime.Parent is not { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } }) return null;
        return System.IO.Directory.Exists(Path.Combine(root.FullName, "host", "fxr")) ? root.FullName : null;
    }

    /// <summary>Runs <c>docker version</c> against the server, as DCP will run it, so that a docker that cannot run (or reach it) is told at once.</summary>
    public async Task CheckAsync(string dockerHost, string? dotNetRoot, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(FilePath)
        {
            ArgumentList = { "-H", dockerHost, "version", "--format", "{{.Server.Version}}" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (dotNetRoot is not null) start.Environment["DOTNET_ROOT"] = dotNetRoot;
        string output, error;
        int exitCode;
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("it did not answer in 30 s");
            }
            (output, error, exitCode) = (await stdout, await stderr, process.ExitCode);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DistributedApplicationException($"Rulidot's docker command ({FilePath}) could not be run: {e.Message}", e);
        }
        if (exitCode != 0)
        {
            string hint = IsFrameworkDependent ? " It is the framework-dependent build: it needs .NET 10 or later (DOTNET_ROOT)." : "";
            throw new DistributedApplicationException(
                $"Rulidot's docker command ({FilePath}) failed (exit code {exitCode}): {(error + output).Trim()}{hint}");
        }
    }
}
