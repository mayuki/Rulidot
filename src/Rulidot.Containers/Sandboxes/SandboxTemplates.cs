using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// Sandboxes that were booted once and saved, for the containers' machines to resume from instead of booting
/// (<see cref="ContainerEngineOptions.SandboxTemplates"/>). A sandbox's boot is the same for every container of a
/// shape (the kernel, the memory, the CPUs and the shapes of the disks): the kernel's start, the base's init and
/// the agent's scripts, a tenth of a second of a warm process and several times that of a new one, most of it code
/// that runs once. A template is that machine at the point where its agent is in it, booted with a placeholder for
/// each disk (<see cref="PlaceholderBlockDevice"/>) and saved (<see cref="KernelSnapshot"/>); a container's machine
/// resumes it with its own disks in the placeholders' places, and its agent mounts the container's disk as the
/// base's init would have.
/// </summary>
/// <remarks>
/// <para>
/// Templates are files of the store (<c>templates/KEY.kwsnap</c>, some 20 MiB each: the memory the booted base
/// uses), made by the first container of a shape and shared by the engine's processes; a process keeps the ones it
/// has used in memory. The key names everything a template depends on, this build of the host among it, so a
/// template is never resumed by another build; the least recently used are deleted past <see cref="KeptFiles"/>
/// (and the grown data disks, <see cref="GrownDiskAsync"/>, past <see cref="KeptDisks"/>).
/// </para>
/// <para>
/// What the machines resumed from one template share is what the base had made up by then: the kernel's boot ID
/// if anything had read it, the seeds of its hash tables. The kernel reseeds its random generator when it is
/// resumed (as for a virtual machine that was forked), so what is drawn afterwards differs, the addresses and
/// stack protectors of the container's processes among it.
/// </para>
/// </remarks>
internal sealed class SandboxTemplates(string directory, Action<string>? log)
{
    // Bump when a template is made another way (what is in it at the snapshot)
    private const int Format = 1;
    private const int KeptFiles = 8, KeptInMemory = 4, KeptDisks = 4;
    private const string Extension = ".kwsnap", DiskPrefix = "disk-", DiskExtension = ".kwsparse";

    private readonly Lock _lock = new();
    // By key, the least recently used first
    private readonly List<(string Key, Task<KernelSnapshot> Template)> _loaded = [];
    private readonly List<Task> _saving = [];
    // The data disk template grown to a size, by kernel and size (GrownDiskAsync)
    private readonly Dictionary<string, Task<KwsparseImage>> _grown = [];

    /// <summary>
    /// What names the template of a sandbox: the kernel file as it is now, the machine's memory and CPUs, the shapes
    /// of its disks in their order, the agent's scripts (they are in the template), and this build of the host,
    /// whose devices' state the snapshot holds.
    /// </summary>
    public static string Key(string kernelPath, int memoryMiB, int cpus, IReadOnlyList<IBlockDevice> disks, string agent)
    {
        var kernel = new FileInfo(kernelPath);
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"format={Format}\n")
            .Append(CultureInfo.InvariantCulture, $"host={typeof(KernelHost).Module.ModuleVersionId:N}\n")
            .Append(CultureInfo.InvariantCulture, $"containers={typeof(SandboxTemplates).Module.ModuleVersionId:N}\n")
            .Append(CultureInfo.InvariantCulture, $"kernel={kernel.FullName}|{kernel.Length}|{kernel.LastWriteTimeUtc.Ticks}\n")
            .Append(CultureInfo.InvariantCulture, $"memory={memoryMiB}\ncpus={cpus}\n")
            .Append("agent=").Append(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(agent)))).Append('\n');
        foreach (var disk in disks)
            text.Append("disk=").Append(PlaceholderBlockDevice.For(disk).GetSnapshotState().Identity).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    private int _made, _resumed;

    /// <summary>The templates this process made (those it took from the store are not counted).</summary>
    public int Made => Volatile.Read(ref _made);

    /// <summary>The machines this process resumed from a template instead of booting them.</summary>
    public int Resumed => Volatile.Read(ref _resumed);

    /// <summary>A machine was resumed from a template.</summary>
    public void CountResumed() => Interlocked.Increment(ref _resumed);

    private string PathOf(string key) => Path.Combine(directory, key + Extension);

    /// <summary>
    /// The image of a new disk of <paramref name="size"/> bytes whose file system fills it: the kernel's data disk
    /// template as a guest has grown it (<see cref="DataDisk.GrowAsync"/>), made once for a kernel and a size and
    /// kept in the store (<c>templates/disk-KEY.kwsparse</c>, some 9 MiB for 16 GiB), so that a container's new disk
    /// and a new volume need no growing when they are first mounted.
    /// </summary>
    public Task<KwsparseImage> GrownDiskAsync(string kernelPath, long size, Func<Task<KwsparseImage>> make)
    {
        var kernel = new FileInfo(kernelPath);
        string identity = string.Create(CultureInfo.InvariantCulture, $"grown={Format}\nkernel={kernel.FullName}|{kernel.Length}|{kernel.LastWriteTimeUtc.Ticks}\nsize={size}\n");
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
        lock (_lock)
        {
            if (_grown.TryGetValue(key, out var found) && !found.IsFaulted && !found.IsCanceled) return found;
            return _grown[key] = Task.Run(() => LoadOrGrowAsync(Path.Combine(directory, DiskPrefix + key + DiskExtension), size, make));
        }
    }

    private async Task<KwsparseImage> LoadOrGrowAsync(string path, long size, Func<Task<KwsparseImage>> make)
    {
        if (File.Exists(path))
        {
            try
            {
                // (its blocks stay in the file: a new disk is copied from there, file to file)
                var loaded = KwsparseImage.OpenFile(path);
                if (loaded.Size == size)
                {
                    Touch(path);
                    return loaded;
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log?.Invoke($"the grown data disk {path} cannot be read ({e.Message}): making it again");
            }
        }
        var grown = await make().ConfigureAwait(false);
        StartTrace.Mark("sandbox: data disk grown");
        try
        {
            Directory.CreateDirectory(directory);
            string temp = $"{path}.{Environment.ProcessId}.tmp";
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                grown.WriteTo(file);
            File.Move(temp, path, overwrite: true);
            Trim(DiskPrefix + "*" + DiskExtension, KeptDisks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"the grown data disk {path} was not saved: {e.Message}");
        }
        return grown;
    }

    /// <summary>
    /// The template of a key: the one this process has, else the store's file, else the one <paramref name="make"/>
    /// makes now, which is saved to the store in the background (<see cref="FlushAsync"/> waits for that). Callers that
    /// ask for the same key meanwhile wait for the same one.
    /// </summary>
    public Task<KernelSnapshot> GetAsync(string key, Func<Task<KernelSnapshot>> make)
    {
        lock (_lock)
        {
            int at = _loaded.FindIndex(l => l.Key == key);
            if (at >= 0)
            {
                var found = _loaded[at];
                if (!found.Template.IsFaulted && !found.Template.IsCanceled)
                {
                    _loaded.RemoveAt(at);
                    _loaded.Add(found);
                    return found.Template;
                }
                _loaded.RemoveAt(at);
            }
            // (not on the caller's thread: another caller may be made to wait for it under the lock's shadow)
            var template = Task.Run(() => LoadOrMakeAsync(key, make));
            _loaded.Add((key, template));
            if (_loaded.Count > KeptInMemory) _loaded.RemoveAt(0);
            return template;
        }
    }

    private async Task<KernelSnapshot> LoadOrMakeAsync(string key, Func<Task<KernelSnapshot>> make)
    {
        string path = PathOf(key);
        if (File.Exists(path))
        {
            try
            {
                var loaded = await KernelSnapshot.LoadAsync(path).ConfigureAwait(false);
                StartTrace.Mark("sandbox: template loaded");
                Touch(path);
                return loaded;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                log?.Invoke($"the sandbox template {path} cannot be read ({e.Message}): making it again");
            }
        }
        var made = await make().ConfigureAwait(false);
        Interlocked.Increment(ref _made);
        StartTrace.Mark("sandbox: template made");
        var saving = SaveAsync(made, path);
        lock (_lock)
        {
            _saving.RemoveAll(s => s.IsCompleted);
            _saving.Add(saving);
        }
        return made;
    }

    private async Task SaveAsync(KernelSnapshot template, string path)
    {
        try
        {
            Directory.CreateDirectory(directory);
            await template.SaveAsync(path).ConfigureAwait(false);
            Trim("*" + Extension, KeptFiles);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The store cannot keep it: this process has it, and the next makes its own
            log?.Invoke($"the sandbox template {path} was not saved: {e.Message}");
        }
    }

    /// <summary>A template that a machine could not resume (it is of another kernel build behind the same file, say): forgotten here and in the store.</summary>
    public void Remove(string key)
    {
        lock (_lock) _loaded.RemoveAll(l => l.Key == key);
        try
        {
            File.Delete(PathOf(key));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Waits for the templates made here to be in the store (before the process ends).</summary>
    public Task FlushAsync()
    {
        lock (_lock) return Task.WhenAll([.. _saving]);
    }

    // The store's files by use: a file's time says when it was last taken, to the day
    private static void Touch(string path)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // (the kernels and builds of the host that made the others are likely gone: a development tree leaves one behind at
    // every build)
    private void Trim(string pattern, int kept)
    {
        try
        {
            foreach (var old in new DirectoryInfo(directory).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Skip(kept))
                old.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
