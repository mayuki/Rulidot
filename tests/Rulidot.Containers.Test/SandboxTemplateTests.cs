using System.Text;
using Rulidot.Containers.Registry;

namespace Rulidot.Containers.Test;

/// <summary>
/// Containers' machines resumed from a template instead of booted (<see cref="ContainerEngineOptions.SandboxTemplates"/>),
/// in this process, of <see cref="TestImage"/> (skipped without the kernel).
/// </summary>
public sealed class SandboxTemplateTests : IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-templates-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private readonly List<ContainerEngine> _engines = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Templates => Path.Combine(_store, "templates");

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var engine in _engines) await engine.DisposeAsync();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    /// <summary>An engine on the store, as another process would open it: with nothing of the others' in memory.</summary>
    private async Task<ContainerEngine> OpenAsync(bool templates = true, List<string>? log = null)
    {
        var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
            SandboxTemplates = templates,
            Log = log is null ? null : message => { lock (log) log.Add(message); },
        });
        _engines.Add(engine);
        if (engine.Images.Find(Image) is null) await engine.Images.PullAsync(Image, cancellationToken: Token);
        return engine;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ContainerEngine engine, ContainerSpec spec)
    {
        var output = new StringBuilder();
        await using var container = await engine.Containers.CreateAsync(spec with { Image = Image, MemoryMiB = spec.MemoryMiB ?? 256 }, Token);
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token);
        lock (output) return (exit.ExitCode, output.ToString());
    }

    private static Task<(int ExitCode, string Output)> RunAsync(ContainerEngine engine, string script)
        => RunAsync(engine, new ContainerSpec { Image = Image, Command = ["sh", "-c", script] });

    [Fact]
    public async Task ContainersOfAShapeResumeTheTemplateThatTheFirstOneMade()
    {
        var engine = await OpenAsync();
        var templates = engine.Containers.Templates!;

        // The first container of the store makes the template, and is itself resumed from it
        Assert.Equal((0, "first\n"), await RunAsync(engine, "echo first; echo mine > /mine"));
        Assert.Equal((1, 1), (templates.Made, templates.Resumed));
        await engine.Containers.FlushTemplatesAsync();
        Assert.Single(Directory.GetFiles(Templates, "*.kwsnap"));
        // (and the image of a new disk that needs no growing: the container's disk was made of it)
        Assert.Single(Directory.GetFiles(Templates, "disk-*.kwsparse"));

        // The next ones resume it: each a machine with its own disk, clock and random numbers
        var second = await RunAsync(engine, "ls /mine 2>/dev/null || echo a-disk-of-its-own; cat /proc/sys/kernel/random/uuid; cat /etc/kept");
        var third = await RunAsync(engine, "ls /mine 2>/dev/null || echo a-disk-of-its-own; cat /proc/sys/kernel/random/uuid; cat /etc/kept");
        Assert.Equal((1, 3), (templates.Made, templates.Resumed));
        Assert.Equal(0, second.ExitCode);
        string[] a = second.Output.Split('\n'), b = third.Output.Split('\n');
        Assert.Equal(("a-disk-of-its-own", "kept"), (a[0], a[2]));
        Assert.Equal(("a-disk-of-its-own", "kept"), (b[0], b[2]));
        Assert.Equal(36, a[1].Length);
        Assert.NotEqual(a[1], b[1]);

        // A container that is started again resumes it too, on the disk it left
        await using (var container = await engine.Containers.CreateAsync(new ContainerSpec { Image = Image, MemoryMiB = 256, Command = ["sh", "-c", "cat /count 2>/dev/null; echo x >> /count"] }, Token))
        {
            var output = new StringBuilder();
            for (int run = 0; run < 2; run++)
            {
                await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
                Assert.Equal(0, (await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token)).ExitCode);
            }
            lock (output) Assert.Equal("x\n", output.ToString());
        }
        Assert.Equal((1, 5), (templates.Made, templates.Resumed));

        // Another engine on the store (another process, as a container's helper is) takes the template from the store
        var other = await OpenAsync();
        Assert.Equal((0, "other\n"), await RunAsync(other, "echo other"));
        Assert.Equal((0, 1), (other.Containers.Templates!.Made, other.Containers.Templates.Resumed));
    }

    /// <summary>
    /// The first container resumed from a template keeps, beside it, the pages of the guest's memory that its machine
    /// wrote as it started (<see cref="Sandboxes.WrittenPagesRecorder"/>); the machines resumed from the template
    /// afterwards, in this process and in another, have them written ahead of their guests, and the list stays as it
    /// was kept. It goes with its template.
    /// </summary>
    [Fact]
    public async Task TheFirstContainerResumedFromATemplateKeepsThePagesItWroteForTheNext()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux tells which pages a process has written");
        var engine = await OpenAsync();
        Assert.Equal((0, "first\n"), await RunAsync(engine, "echo first"));
        await engine.Containers.FlushTemplatesAsync();
        string template = Assert.Single(Directory.GetFiles(Templates, "*.kwsnap"));
        string pages = Path.ChangeExtension(template, ".pages");
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); !File.Exists(pages) && waited.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(50, Token);
        byte[] kept = File.ReadAllBytes(pages);
        Assert.Equal("RLPG", Encoding.ASCII.GetString(kept, 0, 4));
        Assert.Equal(Environment.SystemPageSize, BitConverter.ToInt32(kept, 8));
        int count = BitConverter.ToInt32(kept, 12);
        Assert.Equal(16 + count * 4, kept.Length);
        // (a resumed machine writes some thousands of pages as it starts: the kernel's, the agent's, the command's)
        Assert.InRange(count, 200, 1 << 20);

        // (what the guest has in its memory is its own: the pages written ahead are what they were)
        var second = await RunAsync(engine, "head -c 8388608 /dev/zero | wc -c; printf '%s\\n' second");
        Assert.Equal((0, "8388608\nsecond"), (second.ExitCode, second.Output.Replace(" ", "").Trim()));
        var other = await OpenAsync();
        Assert.Equal((0, "other\n"), await RunAsync(other, "echo other"));
        Assert.Equal(kept, File.ReadAllBytes(pages));

        engine.Containers.Templates!.Remove(Path.GetFileNameWithoutExtension(template));
        Assert.False(File.Exists(pages));
    }

    /// <summary>
    /// A container of two CPUs has a template of its own, and the machine that made it is taken apart at once: stopped
    /// at the snapshot's consistent point, its other CPUs spun in a wait that its tear-down did not end, which gave up
    /// after 10 s (<c>KernelHost.DefaultTearDownTimeout</c>), and the first container of the shape waited for that.
    /// </summary>
    [Fact]
    public async Task AContainerOfTwoCpusHasATemplateMadeWithoutWaitingForItsMachine()
    {
        // (the CPUs the kernel has brought up; the image has no nproc)
        ContainerSpec cpus = new() { Image = Image, Cpus = 2, Command = ["sh", "-c", "grep -c ^processor /proc/cpuinfo"] };
        // A machine of two CPUs runs the SMP kernel, whose precompiled image is another than the one-CPU kernel's.
        // Where the cache has none yet (a new build of the kernel or of Rulidot.Runtime, an empty cache), the first
        // machine of two CPUs builds it (KernelPrecompiler): ten seconds of crossgen2, more beside the other tests.
        // No other test of the project runs such a machine, so that would be in the time measured below, which is
        // for the template's machine alone. A container that boots, of an engine without templates, has the image
        // built first
        var booted = await RunAsync(await OpenAsync(templates: false), cpus);
        Assert.SkipWhen(booted.Output == "1\n", "the kernel file carries no SMP kernel");
        Assert.Equal((0, "2\n"), booted);

        var engine = await OpenAsync();
        var templates = engine.Containers.Templates!;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var first = await RunAsync(engine, cpus);
        var took = started.Elapsed;
        Assert.Equal((0, "2\n"), first);
        Assert.Equal((1, 1), (templates.Made, templates.Resumed));
        Assert.True(took < TimeSpan.FromSeconds(10), $"the first container of two CPUs took {took.TotalSeconds:F1} s");
        Assert.Equal((0, "2\n"), await RunAsync(engine, cpus));
        Assert.Equal((1, 2), (templates.Made, templates.Resumed));
    }

    [Fact]
    public async Task AnotherShapeHasATemplateOfItsOwn()
    {
        var engine = await OpenAsync();
        var templates = engine.Containers.Templates!;
        Assert.Equal((0, "256\n"), await RunAsync(engine, "echo 256"));

        // More memory, and a volume (one more disk): two more templates
        var larger = await RunAsync(engine, new ContainerSpec { Image = Image, MemoryMiB = 384, Command = ["sh", "-c", "grep MemTotal /proc/meminfo"] });
        Assert.Equal(0, larger.ExitCode);
        long kib = long.Parse(larger.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
        Assert.InRange(kib, 300 * 1024, 384 * 1024);
        var mounts = new[] { ContainerMount.Volume("data", "/data") };
        Assert.Equal((0, ""), await RunAsync(engine, new ContainerSpec { Image = Image, Mounts = mounts, Command = ["sh", "-c", "echo kept > /data/x"] }));
        Assert.Equal((0, "kept\n"), await RunAsync(engine, new ContainerSpec { Image = Image, Mounts = mounts, Command = ["cat", "/data/x"] }));
        Assert.Equal((3, 4), (templates.Made, templates.Resumed));
        await engine.Containers.FlushTemplatesAsync();
        Assert.Equal(3, Directory.GetFiles(Templates, "*.kwsnap").Length);
    }

    [Fact]
    public async Task ATemplateThatCannotBeReadIsMadeAgainAndWithoutTemplatesAMachineBoots()
    {
        var engine = await OpenAsync();
        Assert.Equal((0, "first\n"), await RunAsync(engine, "echo first"));
        await engine.Containers.FlushTemplatesAsync();
        string file = Assert.Single(Directory.GetFiles(Templates, "*.kwsnap"));

        // Cut short (a disk that filled up, say): the next engine makes it anew, and says so
        using (var cut = new FileStream(file, FileMode.Open, FileAccess.Write)) cut.SetLength(cut.Length / 2);
        var log = new List<string>();
        var second = await OpenAsync(log: log);
        Assert.Equal((0, "second\n"), await RunAsync(second, "echo second"));
        Assert.Equal((1, 1), (second.Containers.Templates!.Made, second.Containers.Templates.Resumed));
        lock (log) Assert.Contains(log, message => message.Contains("cannot be read"));
        await second.Containers.FlushTemplatesAsync();
        Assert.True(new FileInfo(file).Length > 1 << 20);

        // Without templates nothing is resumed, and nothing is kept in the store for it
        Directory.Delete(Templates, recursive: true);
        var plain = await OpenAsync(templates: false);
        Assert.Null(plain.Containers.Templates);
        Assert.Equal((0, "booted\n"), await RunAsync(plain, "echo booted"));
        Assert.False(Directory.Exists(Templates));
    }
}
