// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Text;
using System.Text.Json;

/// <summary>
/// Rilica, which links the kernel's LLVM bitcode and compiles it to CIL: the commit that upstream/manifest.json pins,
/// fetched to artifacts/rilica/source, or the checkout that the environment variable RILICA_DIR names. Either is
/// built to artifacts/rilica.
/// </summary>
internal sealed class Rilica
{
    /// <summary>Where the sources are.</summary>
    public string Directory { get; }

    /// <summary>The commit that the sources are of.</summary>
    public string Version { get; }

    /// <summary>The tool.</summary>
    public string Tool { get; }

    /// <summary>The helpers that the code it generates calls, merged into the kernel's assembly.</summary>
    public string Runtime { get; }

    private Rilica(string directory, string output)
    {
        Directory = directory;
        Version = Processes.Read("git", ["-C", directory, "describe", "--always", "--dirty", "--abbrev=12", "--exclude=*"]);
        Tool = Path.Combine(output, "tool", "rilica.dll");
        Runtime = Path.Combine(output, "runtime", "Rilica.Runtime.dll");
    }

    public static Rilica Prepare(string root, JsonElement manifest)
    {
        string output = Path.Combine(root, "artifacts", "rilica");
        string? given = Environment.GetEnvironmentVariable("RILICA_DIR");
        var rilica = new Rilica(given is { Length: > 0 } ? Path.GetFullPath(given) : Fetch(Path.Combine(output, "source"), manifest.GetProperty("rilica")), output);
        // Always: a build that is up to date takes a moment, and a stale tool would make another kernel
        Build("Rilica.Cli", rilica.Tool);
        Build("Rilica.Runtime", rilica.Runtime);
        return rilica;

        void Build(string project, string file) => Processes.Run("dotnet",
            ["build", Path.Combine(rilica.Directory, "src", project), "-c", "Release", "-o", Path.GetDirectoryName(file)!, "-v", "quiet", "--nologo"]);
    }

    private static string Fetch(string directory, JsonElement pinned)
    {
        string commit = pinned.GetProperty("commit").GetString()!;
        if (!Path.Exists(Path.Combine(directory, ".git"))) Processes.Run("git", ["init", "-q", directory]);
        if (Processes.Read("git", ["-C", directory, "for-each-ref", "--format=%(objectname)", "refs/heads/pinned-" + commit]) != commit)
        {
            string repository = pinned.GetProperty("repository").GetString()!;
            Console.Error.WriteLine($"Fetching Rilica {commit} from {repository}");
            Processes.Run("git", ["-C", directory, "fetch", "-q", "--depth", "1", repository, $"{commit}:refs/heads/pinned-{commit}"]);
        }
        Processes.Run("git", ["-C", directory, "-c", "advice.detachedHead=false", "checkout", "-q", "-f", "--detach", commit]);
        return directory;
    }

    public void Compile(string kernel, string output, IEnumerable<string> options)
        => Processes.Run("dotnet", [Tool, "compile", kernel, "-o", output, "--host", "rulidot", .. options]);
}

/// <summary>Standard output belongs to the caller's own result (<c>--rilica</c>), so a child's goes to standard error.</summary>
internal static class Processes
{
    public static void Run(string file, IEnumerable<string> arguments) => Start(file, arguments, Console.Error.WriteLine);

    public static string Read(string file, IEnumerable<string> arguments)
    {
        var output = new StringBuilder();
        Start(file, arguments, line => output.AppendLine(line));
        return output.ToString().Trim();
    }

    private static void Start(string file, IEnumerable<string> arguments, Action<string> output)
    {
        using var process = new Process { StartInfo = new(file, arguments) { RedirectStandardOutput = true } };
        process.OutputDataReceived += (_, line) => { if (line.Data is { } text) output(text); };
        process.Start();
        process.BeginOutputReadLine();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} {string.Join(' ', arguments)} failed ({process.ExitCode})");
    }
}
