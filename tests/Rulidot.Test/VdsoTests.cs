using System.Globalization;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The kernel's vDSO (kernel/SOURCE.md, the patch 0010; docs/guest-cpu-engine.md, The guest's clocks without a
/// system call): the guest's C libraries read the clocks from the counter of the guest's CPU, which is the
/// kernel's clock where the kernel's host has told the kernel's CPU its clock, and make no system call for it.
/// </summary>
/// <remarks>
/// What only a program can check (the order of the vDSO's reads and the system call's, several processes at the
/// same time, that no system call is made) is checked by tests/guest/vdsotest in the guest; those tests are
/// skipped until eng/build-guest-vdsotest.sh has built it.
/// </remarks>
public class VdsoTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // (with RULIDOT_CPU_HOST=arm64 on another host the engine's code runs on an emulated CPU: GuestCpuTests)
    private static readonly int Slow = Environment.GetEnvironmentVariable("RULIDOT_CPU_HOST") switch
    {
        "arm64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64,
        "x64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64,
        _ => false,
    } ? 10 : 1;

    private const string InGuest = "/tmp/vdsotest";

    /// <summary>artifacts/guest/vdsotest/vdsotest (eng/build-guest-vdsotest.sh), found above the test's directory; null: not built.</summary>
    private static byte[]? GuestTest()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "artifacts", "guest", "vdsotest", "vdsotest");
            if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
        }
        return null;
    }

    private static byte[] GuestTestOrSkip()
    {
        byte[]? program = GuestTest();
        Assert.SkipWhen(program is null, "the guest's check of the vDSO was not built (eng/build-guest-vdsotest.sh)");
        return program;
    }

    private static async Task<string> RunAsync(LinuxMachine m, string script)
    {
        var r = await m.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], cancellationToken: Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.StandardError}");
        return r.StandardOutput;
    }

    /// <summary>The program into the guest's /tmp, which a snapshot keeps.</summary>
    private static async Task PutAsync(LinuxMachine m, byte[] program)
    {
        var r = await m.ExecuteAsync("sh", ["-c", $"cat > {InGuest} && chmod +x {InGuest}"], new GuestProcessOptions { StandardInput = program }, Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.StandardError}");
    }

    /// <summary>The guest's check: everything it checked is in its output, a line each, and it must have passed.</summary>
    private static async Task<string> CheckAsync(LinuxMachine m, int milliseconds, int processes)
    {
        var r = await m.ExecuteAsync(InGuest, [milliseconds.ToString(CultureInfo.InvariantCulture), processes.ToString(CultureInfo.InvariantCulture)],
            new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(2 * Slow) }, Token);
        Assert.True(r.ExitCode == 0 && r.StandardOutput.EndsWith("vdsotest: passed\n", StringComparison.Ordinal), $"exit {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        Assert.DoesNotContain("FAIL", r.StandardOutput);
        // (the part that shows that no system call is made is skipped by a kernel without seccomp filters: not this one)
        Assert.DoesNotContain("skipped", r.StandardOutput);
        Assert.Contains("ok: CLOCK_MONOTONIC without a system call\n", r.StandardOutput);
        Assert.Contains("ok: CLOCK_REALTIME without a system call\n", r.StandardOutput);
        Assert.Contains("ok: gettimeofday without a system call\n", r.StandardOutput);
        return r.StandardOutput;
    }

    /// <summary>The mappings of a process by their names, and its auxiliary vector as pairs of 64-bit words.</summary>
    private static async Task<(string[] Maps, Dictionary<ulong, ulong> Auxv)> ProcessAsync(LinuxMachine m)
    {
        string[] maps = (await RunAsync(m, "grep -E '\\[(vdso|vvar|sigpage)\\]' /proc/self/maps || true")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var auxv = new Dictionary<ulong, ulong>();
        foreach (string line in (await RunAsync(m, "od -A n -t x8 -v /proc/self/auxv")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < words.Length; i += 2) auxv[ulong.Parse(words[i], NumberStyles.HexNumber)] = ulong.Parse(words[i + 1], NumberStyles.HexNumber);
        }
        return (maps, auxv);
    }

    private const ulong AtSysinfoEhdr = 33;

    private static (ulong Start, ulong End, string Rights) Range(string[] maps, string name)
    {
        string line = Assert.Single(maps, l => l.EndsWith(name, StringComparison.Ordinal));
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] range = parts[0].Split('-');
        return (ulong.Parse(range[0], NumberStyles.HexNumber), ulong.Parse(range[1], NumberStyles.HexNumber), parts[1]);
    }

    [Fact]
    public async Task EveryProcessHasTheVdsoWhereItsAuxiliaryVectorSays()
    {
        await using var m = BootedMachine.CreateOrSkip();
        await m.StartAsync(Token);
        var (maps, auxv) = await ProcessAsync(m);
        // Its code, a page that the process may run, and before it the pages of its data, which it may only read
        var code = Range(maps, "[vdso]");
        var data = Range(maps, "[vvar]");
        Assert.Equal("r-xp", code.Rights);
        Assert.Equal("r--p", data.Rights);
        Assert.Equal(code.Start, data.End);
        Assert.True(code.End > code.Start && data.End - data.Start >= 4096);
        Assert.Equal(code.Start, auxv[AtSysinfoEhdr]);
        // (the signal trampoline is its own page still: the vDSO has none)
        Assert.Equal("r-xp", Range(maps, "[sigpage]").Rights);
        // The C library's clock is the kernel's: busybox's date (musl, which has the time from the vDSO) and the
        // host agree to the second or two that the question takes
        long guest = long.Parse((await RunAsync(m, "date +%s")).Trim(), CultureInfo.InvariantCulture);
        Assert.InRange(guest, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
    }

    [Fact]
    public async Task AKernelAskedForNoVdsoMapsNone()
    {
        // kw.vdso=0: nothing mapped and nothing said, and the C library makes its system calls as it did
        await using var m = BootedMachine.CreateOrSkip(o => o with { ExtraCommandLine = "kw.vdso=0" });
        await m.StartAsync(Token);
        var (maps, auxv) = await ProcessAsync(m);
        Assert.DoesNotContain(maps, l => l.Contains("[vdso]") || l.Contains("[vvar]"));
        Assert.Equal(0UL, auxv.GetValueOrDefault(AtSysinfoEhdr));
        Assert.Single(maps, l => l.EndsWith("[sigpage]", StringComparison.Ordinal));
        long guest = long.Parse((await RunAsync(m, "date +%s")).Trim(), CultureInfo.InvariantCulture);
        Assert.InRange(guest, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
    }

    /// <summary>
    /// The guest's own check, on each kind of engine and on one CPU and several: the vDSO's functions by the names
    /// and the version that the C libraries look up; every clock's reads in order with the system call's; processes
    /// that read the clock at the same time (on several CPUs, each an engine of its own with the one clock); and
    /// the clocks read while the kernel refuses the system calls.
    /// </summary>
    [Theory]
    [InlineData(GuestCpuEngine.Jit, 1)]
    [InlineData(GuestCpuEngine.Jit, 3)]
    [InlineData(GuestCpuEngine.IL, 1)]
    [InlineData(GuestCpuEngine.IL, 2)]
    [InlineData(GuestCpuEngine.Interpreter, 1)]
    [InlineData(GuestCpuEngine.Interpreter, 2)]
    public async Task TheGuestReadsItsClocksWithoutASystemCall(GuestCpuEngine engine, int cpus)
    {
        byte[] program = GuestTestOrSkip();
        await using var m = BootedMachine.CreateOrSkip(o => o with { CpuEngine = engine, Cpus = cpus });
        await m.StartAsync(Token);
        await PutAsync(m, program);
        string output = await CheckAsync(m, 300, 4);
        Assert.Contains("ok: 4 processes read CLOCK_MONOTONIC at the same time", output);
        Assert.Contains("ok: __kernel_clock_gettime, __kernel_gettimeofday and __kernel_clock_getres of the version LINUX_2.6.39\n", output);
    }

    /// <summary>
    /// The clocks read for seconds on four CPUs, by the vDSO and the system call in turns and by four processes at
    /// once, while the kernel writes the vDSO's data at every tick on whichever CPU has it: a reader must never see
    /// the data in the middle of a write. Where the host does not order stores (arm64) that is the kernel's memory
    /// barriers alone, which were once lost when the kernel was built (kernel/patches, 0012): a clock then went back
    /// by a tick now and then, in a run of seconds and seldom in a short one.
    /// </summary>
    [Fact]
    public async Task TheClocksNeverGoBackOnFourCpus()
    {
        byte[] program = GuestTestOrSkip();
        await using var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 4 });
        await m.StartAsync(Token);
        await PutAsync(m, program);
        string output = await CheckAsync(m, 4000, 4);
        Assert.Contains("ok: 4 processes read CLOCK_MONOTONIC at the same time", output);
        Assert.DoesNotContain("out of order", output);
    }

    /// <summary>
    /// A snapshot restored in another instance of the kernel, with another CPU and another clock of the host's: the
    /// monotonic clock goes on from where it was, the realtime clock is the host's again, and what the vDSO computes
    /// from its data of before and the counter of now is the kernel's time still.
    /// </summary>
    [Fact]
    public async Task TheVdsosClocksGoOnInARestoredSnapshot()
    {
        byte[] program = GuestTestOrSkip();
        KernelSnapshot snapshot;
        double before;
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 2 }))
        {
            await m.StartAsync(Token);
            await BootedMachine.WaitForShellAsync(m);
            await PutAsync(m, program);
            await CheckAsync(m, 100, 2);
            before = double.Parse((await RunAsync(m, "cat /proc/uptime")).Split(' ')[0], CultureInfo.InvariantCulture);
            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            await m.Completion.WaitAsync(BootedMachine.CommandTimeout, Token);
        }
        // (time that the guest must not see pass)
        await Task.Delay(TimeSpan.FromSeconds(3), Token);
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 2, Restore = KernelSnapshot.ReadFrom(stream), CpuEngine = GuestCpuEngine.IL }))
        {
            await m.StartAsync(Token);
            await CheckAsync(m, 300, 4);
            double after = double.Parse((await RunAsync(m, "cat /proc/uptime")).Split(' ')[0], CultureInfo.InvariantCulture);
            Assert.InRange(after, before, before + started.Elapsed.TotalSeconds + 0.5);
            long guest = long.Parse((await RunAsync(m, "date +%s")).Trim(), CultureInfo.InvariantCulture);
            Assert.InRange(guest, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
        }
    }
}
