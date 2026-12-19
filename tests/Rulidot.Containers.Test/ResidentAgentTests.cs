using System.Text;
using Rulidot.Containers.Sandboxes;

namespace Rulidot.Containers.Test;

/// <summary>A sandbox's machine with the agent kept running in it (<c>rulidoc serve</c>, as a sandbox template has it), booted once for the tests.</summary>
public sealed class ResidentAgentMachine : IAsyncLifetime
{
    private readonly string _disk = Path.Combine(Path.GetTempPath(), "rulidot-serve-" + Guid.NewGuid().ToString("N") + ".img");

    internal Sandbox? Sandbox { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) return;
        Sandbox = await Sandbox.BootAsync(new SandboxOptions { DiskPath = _disk, MemoryMiB = 256, DiskSize = 64 << 20 }, CancellationToken.None);
        var started = await Sandbox.Machine.ExecuteAsync(ResidentAgentTests.Rulidoc, ["serve"], new GuestProcessOptions { User = "root", WorkingDirectory = "/" });
        Assert.Equal(0, started.ExitCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (Sandbox is not null) await Sandbox.DisposeAsync();
        File.Delete(_disk);
    }
}

/// <summary>
/// The agent kept running in a sandbox template (<c>rulidoc serve</c>): what the host asks on its port, on kwtty's
/// protocol, it runs as the guest's kwtty would, on pipes or on a terminal (skipped without the kernel).
/// </summary>
public sealed class ResidentAgentTests(ResidentAgentMachine machine) : IClassFixture<ResidentAgentMachine>
{
    internal const string Rulidoc = "/run/kw-ctr/rulidoc";
    private const string Busybox = "/bin/busybox";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private LinuxMachine Machine
    {
        get
        {
            Assert.SkipWhen(machine.Sandbox is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
            return machine.Sandbox!.Machine;
        }
    }

    private static GuestProcessOptions Served(ReadOnlyMemory<byte> input = default)
        => new() { User = "root", WorkingDirectory = "/", StandardInput = input, Timeout = TimeSpan.FromSeconds(60), ServerPort = Sandbox.ServePort };

    [Fact]
    public async Task AProgramOnPipesHasItsInputOutputErrorsAndExitCode()
    {
        var result = await Machine.ExecuteAsync(Busybox, ["sh", "-c", "read x; echo out:$x; echo err >&2; exit 7"], Served("in\n"u8.ToArray()), Token);
        Assert.Equal((7, "out:in\n", "err\n"), (result.ExitCode, result.StandardOutput, result.StandardError));
    }

    [Fact]
    public async Task AProgramThatReadsItsInputToTheEndBeforeItWritesHasTheEnd()
    {
        // (as rulidoc prepare does: nothing wakes the agent between the end of the input and the program's end)
        var result = await Machine.ExecuteAsync(Busybox, ["sh", "-c", "cat > /tmp/in; wc -c < /tmp/in"], Served("abc"u8.ToArray()), Token);
        Assert.Equal((0, "3"), (result.ExitCode, result.StandardOutput.Trim()));
    }

    [Fact]
    public async Task ItsEnvironmentAndWorkingDirectoryAreTheOnesAskedFor()
    {
        var result = await Machine.ExecuteAsync(Busybox, ["sh", "-c", "echo $X; pwd"], Served() with { WorkingDirectory = "/tmp", Environment = new Dictionary<string, string> { ["X"] = "y" } }, Token);
        Assert.Equal((0, "y\n/tmp\n"), (result.ExitCode, result.StandardOutput));
    }

    [Fact]
    public async Task RulidocsOwnCommandsRunAsTheyDoThroughKwtty()
    {
        var served = await Machine.ExecuteAsync(Rulidoc, ["version"], Served(), Token);
        var kwtty = await Machine.ExecuteAsync(Rulidoc, ["version"], Served() with { ServerPort = null }, Token);
        Assert.Equal(0, served.ExitCode);
        Assert.StartsWith("rulidoc-source ", served.StandardOutput);
        Assert.Equal(kwtty.StandardOutput, served.StandardOutput);
        var usage = await Machine.ExecuteAsync(Rulidoc, ["start"], Served(), Token);
        Assert.Equal((2, "usage: rulidoc start HOSTNAME EXEC...\n"), (usage.ExitCode, usage.StandardError));
    }

    [Fact]
    public async Task AProgramThatIsNotThereEndsWith127()
    {
        var result = await Machine.ExecuteAsync("/bin/no-such-program", [], Served(), Token);
        Assert.Equal(127, result.ExitCode);
        Assert.Contains("cannot run /bin/no-such-program", result.StandardError);
    }

    [Fact]
    public async Task AProgramEndedByASignalSaysSo()
    {
        var killed = await Machine.ExecuteAsync(Busybox, ["sh", "-c", "kill -TERM $$"], Served(), Token);
        Assert.Equal(("TERM", (int?)null), (killed.Status.Signal, killed.Status.ExitCode));

        await using var sleeping = await Machine.SpawnAsync(Busybox, ["sleep", "60"], Served() with { Timeout = null }, Token);
        await sleeping.KillAsync("KILL", Token);
        var status = await sleeping.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal("KILL", status.Signal);
    }

    [Fact]
    public async Task MuchInputAndOutputAtOnceDoNotWaitForOneAnother()
    {
        // (more than the pipes hold either way: the program writes while the host is still sending)
        var input = new byte[1 << 20];
        new Random(1).NextBytes(input);
        var result = await Machine.ExecuteAsync(Busybox, ["cat"], Served(input), Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(input, result.StandardOutputBytes);
    }

    [Fact]
    public async Task AProgramOnATerminalHasItsSizeAndItsResize()
    {
        await using var process = await Machine.SpawnAsync(Busybox, ["sh", "-c", "tty; stty size; read x; stty size; echo got:$x"],
            Served() with { Timeout = null, Terminal = new GuestTerminal(100, 30, "xterm") }, Token);
        Assert.True(process.IsTerminal);
        var output = new StringBuilder();
        var reading = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            int n;
            while ((n = await process.StandardOutput.ReadAsync(buffer, Token)) > 0)
                lock (output) output.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }, Token);
        async Task WaitForAsync(string text)
        {
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(30); await Task.Delay(20, Token))
                lock (output) if (output.ToString().Contains(text)) return;
            lock (output) Assert.Fail($"no \"{text}\" in: {output}");
        }
        await WaitForAsync("30 100\r\n");
        await process.ResizeAsync(120, 40, Token);
        await process.StandardInput.WriteAsync("ok\r"u8.ToArray(), Token);
        Assert.Equal(0, (await process.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token)).ExitCode);
        await reading;
        lock (output)
        {
            string text = output.ToString();
            Assert.StartsWith("/dev/pts/", text);
            Assert.Contains("40 120\r\ngot:ok\r\n", text);
        }
    }

    [Fact]
    public async Task APortWhereNothingListensIsRefusedAtOnce()
    {
        var refused = await Assert.ThrowsAsync<GuestProcessException>(() => Machine.ExecuteAsync(Busybox, ["true"], Served() with { ServerPort = 1099 }, Token));
        Assert.Equal("ECONNREFUSED", refused.Code);
    }

    [Fact]
    public async Task AnotherUserThanRootIsRefused()
    {
        var refused = await Assert.ThrowsAsync<GuestProcessException>(() => Machine.ExecuteAsync(Busybox, ["true"], Served() with { User = "nobody" }, Token));
        Assert.Contains("root", refused.Message);
    }
}

/// <summary>A sandbox whose machine has no resident agent: what it asks goes through kwtty, from the first refusal on.</summary>
public sealed class ResidentAgentFallbackTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASandboxWhoseAgentDoesNotAnswerAsksKwtty()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        string disk = Path.Combine(Path.GetTempPath(), "rulidot-serve-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            await using var sandbox = await Sandbox.BootAsync(new SandboxOptions { DiskPath = disk, MemoryMiB = 256, DiskSize = 64 << 20 }, Token);
            Assert.False(sandbox.AsksTheResidentAgent);
            sandbox.AskTheResidentAgent();
            var tar = new MemoryStream();
            using (var writer = new System.Formats.Tar.TarWriter(tar, leaveOpen: true))
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "hello.txt") { DataStream = new MemoryStream("hi"u8.ToArray()) });
            tar.Position = 0;
            await sandbox.ExtractAsync("/", tar, Token);
            Assert.False(sandbox.AsksTheResidentAgent);
            Assert.StartsWith("2 ", await sandbox.StatAsync("/hello.txt", Token));
        }
        finally
        {
            File.Delete(disk);
        }
    }
}
