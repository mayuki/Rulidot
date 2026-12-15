using System.Diagnostics;
using Rulidot.Containers;

namespace Rulidot.Aspire.Hosting;

/// <summary>
/// What an AppHost that ended without cleaning up (killed, or stopped before DCP was done) left: its containers ended
/// with its process, so DCP's own harvest at start-up, which removes only the running containers of DCPs that have
/// ended (as Docker's outlive the AppHost), passes them by. Removed by the same rule, before DCP starts: a container
/// DCP created (its creator labels), not persistent, not running, whose creating DCP process has ended. DCP's harvest
/// then removes their networks and volumes.
/// </summary>
internal static class AbandonedResources
{
    public const string CreatorProcessIdLabel = "com.microsoft.developer.usvc-dev.creatorProcessId";
    public const string PersistentLabel = "com.microsoft.developer.usvc-dev.persistent";

    /// <summary>Whether a container is one to remove.</summary>
    public static bool IsAbandoned(ContainerStatus status, int? ownerPid, IReadOnlyDictionary<string, string> labels, Func<int, bool> processRuns) =>
        status is ContainerStatus.Created or ContainerStatus.Exited
        && ownerPid is null
        && labels.TryGetValue(PersistentLabel, out string? persistent) && persistent == "false"
        && labels.TryGetValue(CreatorProcessIdLabel, out string? creator) && int.TryParse(creator, out int pid)
        && !processRuns(pid);

    public static async Task<IReadOnlyList<string>> RemoveContainersAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        var removed = new List<string>();
        foreach (var container in engine.Containers.List(all: true).Where(c => IsAbandoned(c.Status, c.OwnerPid, c.Labels, ProcessRuns)))
        {
            try
            {
                await engine.Containers.RemoveAsync(container.Id, force: true, cancellationToken, removeVolumes: true);
                removed.Add(container.Name);
            }
            catch (ContainerNotFoundException)
            {
            }
        }
        return removed;
    }

    // A process of that ID: it may be another than the one that created the container (IDs are reused), which only
    // leaves the container for the next time
    public static bool ProcessRuns(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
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

    /// <summary>The sockets of servers whose processes have ended (named <c>rulidot-aspire-PID-N.sock</c>).</summary>
    public static void RemoveStaleSockets(string directory)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;
        foreach (string socket in Directory.EnumerateFiles(directory, "rulidot-aspire-*.sock"))
        {
            string[] parts = Path.GetFileNameWithoutExtension(socket).Split('-');
            if (parts.Length != 4 || !int.TryParse(parts[2], out int pid) || pid == Environment.ProcessId || ProcessRuns(pid)) continue;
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
}
