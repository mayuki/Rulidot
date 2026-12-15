using System.Diagnostics;
using System.Globalization;
using DotNet.Testcontainers.Containers;
using Rulidot.Containers;

namespace Rulidot.Testcontainers;

/// <summary>
/// The Testcontainers sessions that run on Rulidot in their test processes, a file each in the store
/// (<c>run/testcontainers/SESSION.session</c>: the process ID and its start time), so that what a process that was
/// killed left can be removed. Testcontainers labels what it creates with its session
/// (<c>org.testcontainers.resource-reaper-session</c>), which Ryuk removes once the test process is gone; in the test
/// process there is no Ryuk to outlive it, so the session's resources are removed when the process ends, and those of
/// sessions whose processes ended without that, when the next one starts. Sessions of other kinds (Testcontainers on
/// <c>rulic daemon</c>, which removes its own through its Ryuk) have no file and are never touched.
/// </summary>
internal sealed class TestcontainersSessions(string directory)
{
    private const string Extension = ".session";

    public string Directory { get; } = directory;

    public static TestcontainersSessions For(ContainerEngine engine) => new(Path.Combine(engine.StoreDirectory, "run", "testcontainers"));

    public void Register(Guid session, int processId, DateTimeOffset processStarted)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(PathOf(session), $"{processId.ToString(CultureInfo.InvariantCulture)} {processStarted.UtcTicks.ToString(CultureInfo.InvariantCulture)}\n");
    }

    public void Unregister(Guid session)
    {
        try
        {
            File.Delete(PathOf(session));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The sessions whose processes have ended.</summary>
    public IReadOnlyList<Guid> Ended(Func<int, DateTimeOffset?, bool> processRuns)
    {
        if (!System.IO.Directory.Exists(Directory)) return [];
        var ended = new List<Guid>();
        foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var session)) continue;
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue; // being written or removed
            }
            string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 1 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) continue;
            DateTimeOffset? started = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                ? new DateTimeOffset(ticks, TimeSpan.Zero)
                : null;
            if (!processRuns(pid, started)) ended.Add(session);
        }
        return ended;
    }

    /// <summary>Removes a session's containers (with their anonymous volumes), networks and volumes, as Ryuk would.</summary>
    public static async Task<int> RemoveResourcesAsync(ContainerEngine engine, Guid session, Action<string>? log, CancellationToken cancellationToken)
    {
        string id = session.ToString("D");
        bool Mine(IReadOnlyDictionary<string, string> labels) => labels.TryGetValue(ResourceReaper.ResourceReaperSessionLabel, out string? value) && value == id;
        int removed = 0;
        foreach (var container in engine.Containers.List(all: true).Where(c => Mine(c.Labels)))
            removed += await TryAsync(() => engine.Containers.RemoveAsync(container.Id, force: true, cancellationToken, removeVolumes: true), $"container {container.Name}");
        foreach (var network in engine.Networks.List().Where(n => Mine(n.Labels)))
            removed += await TryAsync(() => engine.Networks.RemoveAsync(network.Id, cancellationToken), $"network {network.Name}");
        foreach (var volume in engine.Volumes.List().Where(v => Mine(v.Labels)))
            removed += await TryAsync(() => engine.Volumes.RemoveAsync(volume.Name, cancellationToken), $"volume {volume.Name}");
        return removed;

        async Task<int> TryAsync(Func<Task> remove, string what)
        {
            try
            {
                await remove();
                return 1;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Gone already (another process cleaning the same session), or in use
                log?.Invoke($"removing {what} of Testcontainers session {id}: {e.Message}");
                return 0;
            }
        }
    }

    /// <summary>
    /// Whether the process that wrote a session's file runs: one of that ID that started when it says (IDs are
    /// reused). A process this one may not look at counts as running.
    /// </summary>
    public static bool ProcessRuns(int pid, DateTimeOffset? started)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (started is not { } expected) return true;
            try
            {
                return (process.StartTime.ToUniversalTime() - expected.UtcDateTime).Duration() < TimeSpan.FromSeconds(2);
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                return true;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The sockets of servers whose processes have ended (named <c>rulidot-testcontainers-PID-N.sock</c>).</summary>
    public static void RemoveStaleSockets(string directory)
    {
        if (OperatingSystem.IsWindows() || !System.IO.Directory.Exists(directory)) return;
        foreach (string socket in System.IO.Directory.EnumerateFiles(directory, "rulidot-testcontainers-*.sock"))
        {
            string[] parts = Path.GetFileNameWithoutExtension(socket).Split('-');
            if (parts.Length != 4 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                || pid == Environment.ProcessId || ProcessRuns(pid, null)) continue;
            try
            {
                File.Delete(socket);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private string PathOf(Guid session) => Path.Combine(Directory, session.ToString("D") + Extension);
}
