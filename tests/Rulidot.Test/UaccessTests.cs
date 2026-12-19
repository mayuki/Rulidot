using System.Globalization;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The kernel's reads of strings in user memory (kernel/SOURCE.md, the patches 0013 and 0014): strnlen_user() and
/// strncpy_from_user() read a page of the string at a time, where Linux's generic ones walk the page tables again for
/// every word or byte. What a program sees of them must be what Linux answers: paths, symlink targets, a task's name,
/// a mount's type and execve()'s arguments and environment, at every alignment, across pages and before a page that
/// cannot be read; while another thread takes that page away or changes the string; and after a fork.
/// </summary>
/// <remarks>
/// The checks are tests/guest/uaccesstest's, a program in the guest; these tests are skipped until
/// eng/build-guest-uaccesstest.sh has built it. What no system call shows (the bytes of the kernel's buffer after the
/// NUL, and that the same pages are read in the same order) tests/kernel/uaccess compares with Linux's generic code.
/// </remarks>
public class UaccessTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // (with RULIDOT_CPU_HOST=arm64 on another host the engine's code runs on an emulated CPU: GuestCpuTests)
    private static readonly int Slow = Environment.GetEnvironmentVariable("RULIDOT_CPU_HOST") switch
    {
        "arm64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64,
        "x64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64,
        _ => false,
    } ? 10 : 1;

    private const string InGuest = "/tmp/uaccesstest";

    /// <summary>artifacts/guest/uaccesstest/uaccesstest (eng/build-guest-uaccesstest.sh), found above the test's directory; null: not built.</summary>
    private static byte[]? GuestTest()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "artifacts", "guest", "uaccesstest", "uaccesstest");
            if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
        }
        return null;
    }

    private static byte[] GuestTestOrSkip()
    {
        byte[]? program = GuestTest();
        Assert.SkipWhen(program is null, "the guest's check of the kernel's reads of strings was not built (eng/build-guest-uaccesstest.sh)");
        return program;
    }

    /// <summary>The program into the guest's /tmp, which a snapshot keeps.</summary>
    private static async Task PutAsync(LinuxMachine m, byte[] program)
    {
        var r = await m.ExecuteAsync("sh", ["-c", $"cat > {InGuest} && chmod +x {InGuest}"], new GuestProcessOptions { StandardInput = program }, Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.StandardError}");
    }

    /// <summary>The guest's check: everything it checked is in its output, a line each, and it must have passed.</summary>
    private static async Task<string> CheckAsync(LinuxMachine m, int rounds)
    {
        var r = await m.ExecuteAsync(InGuest, [rounds.ToString(CultureInfo.InvariantCulture)],
            new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(2 * Slow) }, Token);
        Assert.True(r.ExitCode == 0 && r.StandardOutput.EndsWith("uaccesstest: passed\n", StringComparison.Ordinal), $"exit {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        Assert.DoesNotContain("FAIL", r.StandardOutput);
        // (each part said what it checked)
        Assert.Contains("ok: symlink targets of 0 to 8,193 bytes", r.StandardOutput);
        Assert.Contains("ok: task names of 0 to 24 bytes, read to 15", r.StandardOutput);
        Assert.Contains("ok: mount types of 0 to 8,193 bytes", r.StandardOutput);
        Assert.Contains("ok: execve() arguments and environment of 0 to 32,768 bytes", r.StandardOutput);
        Assert.Contains("ok: execve() with an argument of 131,072 bytes: E2BIG\n", r.StandardOutput);
        Assert.Contains("ok: execve() with an argument of 131,071 bytes\n", r.StandardOutput);
        Assert.Contains("ok: each process's own string after a fork, 20 times\n", r.StandardOutput);
        return r.StandardOutput;
    }

    /// <summary>
    /// The guest's check on each kind of engine and on one CPU and several: on several, the other thread takes the
    /// page away or changes the string while the kernel reads it, on another CPU.
    /// </summary>
    [Theory]
    [InlineData(GuestCpuEngine.Jit, 1)]
    [InlineData(GuestCpuEngine.Jit, 4)]
    [InlineData(GuestCpuEngine.IL, 1)]
    [InlineData(GuestCpuEngine.IL, 2)]
    [InlineData(GuestCpuEngine.Interpreter, 1)]
    [InlineData(GuestCpuEngine.Interpreter, 2)]
    public async Task TheKernelReadsStringsInUserMemoryAsLinuxDoes(GuestCpuEngine engine, int cpus)
    {
        byte[] program = GuestTestOrSkip();
        await using var m = BootedMachine.CreateOrSkip(o => o with { CpuEngine = engine, Cpus = cpus });
        await m.StartAsync(Token);
        await PutAsync(m, program);
        string output = await CheckAsync(m, 2000);
        Assert.Contains("ok: strings on a page that another thread takes away and gives back: 2000 rounds", output);
        Assert.Contains("ok: a string whose byte 20 of 40 another thread makes NUL and not again: 2000 rounds", output);
    }

    /// <summary>
    /// A snapshot restored in another instance of the kernel: the processes and the page tables that it reads strings
    /// through are the snapshot's, its CPUs others.
    /// </summary>
    [Fact]
    public async Task TheKernelReadsStringsInUserMemoryInARestoredSnapshot()
    {
        byte[] program = GuestTestOrSkip();
        KernelSnapshot snapshot;
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 2 }))
        {
            await m.StartAsync(Token);
            await BootedMachine.WaitForShellAsync(m);
            await PutAsync(m, program);
            await CheckAsync(m, 200);
            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            await m.Completion.WaitAsync(BootedMachine.CommandTimeout, Token);
        }
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 2, Restore = KernelSnapshot.ReadFrom(stream), CpuEngine = GuestCpuEngine.IL }))
        {
            await m.StartAsync(Token);
            await CheckAsync(m, 2000);
        }
    }
}
