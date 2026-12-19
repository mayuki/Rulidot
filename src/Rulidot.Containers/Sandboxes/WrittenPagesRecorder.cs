using Rulidot.Host;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// For a template that has no list of written pages yet (<see cref="SnapshotMemory.WrittenPages"/>): the pages of
/// the guest's memory that a container's machine resumed from it writes as it starts, for the store to keep beside the
/// template (<see cref="SandboxTemplates.KeepWrittenPages"/>), so that the machines resumed from it afterwards have
/// them written ahead of their guests.
/// </summary>
/// <remarks>
/// <para>
/// The pages are asked of the machine at the steps of a start (<see cref="Step"/>): once the agent answers, once the
/// container's root is prepared, once its command runs, and once the command has ended if it ends within
/// <see cref="CommandTime"/>. Each step's new pages follow the ones before, by address, which is about the order in
/// which a machine resumed from the template writes them: the writer goes through them in that order while the guest
/// works, and is ahead of it.
/// </para>
/// <para>
/// What comes before the command is every container's: the kernel's resume, the agent's preparing of the root, the
/// start of the command's process. The command's own start differs from one container to the next, but much of it is
/// the same for any program (its exec in the kernel, its first pages, its end): a short command's start is taken too,
/// up to <see cref="MostOfTheCommand"/> pages; of a command that runs on, or writes more, only what came before it is
/// kept.
/// </para>
/// </remarks>
internal sealed class WrittenPagesRecorder(LinuxMachine machine, SandboxTemplates templates, string key, KernelSnapshot template)
{
    /// <summary>How long after the command's start its end is waited for, to take the pages of its start.</summary>
    public static readonly TimeSpan CommandTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The pages that the command's start may add, at most: 16 MiB of the system's pages (4,096 of 4 KiB, 1,024 of
    /// 16 KiB).
    /// </summary>
    public static readonly int MostOfTheCommand = (16 << 20) / Environment.SystemPageSize;

    // The steps up to the command's start: what a list is not kept without
    private const int StepsToTheCommand = 3;

    private readonly Lock _lock = new();
    private readonly HashSet<int> _seen = [];
    private readonly List<int> _pages = [];
    private int _steps;
    private bool _done;

    /// <summary>
    /// Adds the pages the machine has written since the last step, unless there are more than <paramref name="most"/>
    /// of them. Nothing once the list is kept or abandoned, or where the system does not tell.
    /// </summary>
    public void Step(int most = int.MaxValue)
    {
        lock (_lock)
        {
            if (_done) return;
            if (machine.GetWrittenMemoryPages() is not { } written)
            {
                _done = true;
                return;
            }
            var added = written.Where(page => !_seen.Contains(page)).ToList();
            StartTrace.Mark($"sandbox: written pages, step {_steps + 1}: {added.Count} more");
            if (added.Count > most) return;
            _seen.UnionWith(added);
            _pages.AddRange(added);
            _steps++;
        }
    }

    /// <summary>Keeps the list, where it has come as far as the command's start; nothing is added afterwards.</summary>
    public void Keep()
    {
        int[] pages;
        lock (_lock)
        {
            if (_done) return;
            _done = true;
            if (_steps < StepsToTheCommand || _pages.Count == 0) return;
            pages = [.. _pages];
        }
        templates.KeepWrittenPages(key, template, pages);
        StartTrace.Mark($"sandbox: {pages.Length} written pages kept");
    }
}
