namespace Rulidot.Test;

public class LifecycleTests
{
    [Fact]
    public async Task PowerOffEndsTheMachine()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        var states = new List<LinuxMachineState>();
        machine.StateChanged += (_, s) => { lock (states) states.Add(s); };

        await machine.StartAsync(TestContext.Current.CancellationToken);
        await BootedMachine.WaitForShellAsync(machine);
        machine.SendConsoleInput("poweroff\r");
        var result = await machine.Completion.WaitAsync(BootedMachine.BootTimeout, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Code);
        Assert.Equal(Host.ExitKind.Halt, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
        Assert.Contains("reboot: Power down", machine.ConsoleText);
        lock (states) Assert.Equal([LinuxMachineState.Starting, LinuxMachineState.Running, LinuxMachineState.Stopped], states);
    }

    [Fact]
    public async Task TheEndIsSaidBeforeCompletionCompletes()
    {
        // Whoever awaits Completion goes on in another thread: the handlers have run by then, and the last of them
        // found how the machine ended
        await using var machine = BootedMachine.CreateOrSkip();
        var seen = new List<(LinuxMachineState State, bool Completed, Host.ExitKind? Kind)>();
        machine.StateChanged += (_, s) =>
        {
            Thread.Sleep(s == LinuxMachineState.Stopped ? 200 : 0); // (a handler that takes its time)
            lock (seen) seen.Add((s, machine.Completion.IsCompleted, machine.ExitResult?.Kind));
        };
        await machine.StartAsync(TestContext.Current.CancellationToken);
        await BootedMachine.WaitForShellAsync(machine);
        Assert.Null(machine.ExitResult);

        var result = await machine.StopAsync();
        lock (seen)
        {
            Assert.Equal((LinuxMachineState.Stopped, false, result.Kind), seen[^1]);
            Assert.Single(seen, e => e.State == LinuxMachineState.Stopped);
        }
        Assert.Same(result, machine.ExitResult);
    }

    [Fact]
    public async Task StopAsyncStopsARunningMachine()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(TestContext.Current.CancellationToken);
        await BootedMachine.WaitForShellAsync(machine);

        var result = await machine.StopAsync();
        Assert.Equal(Host.ExitKind.Stopped, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => machine.WaitForConsoleOutputAsync("never printed", TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => machine.StartAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A disposed machine is taken apart (its memory freed), and its compiled kernel goes to the next machine of the
    /// process, which then does not load the kernel again (<see cref="LinuxMachine.KernelReuse"/>).
    /// </summary>
    [Fact]
    public async Task ADisposedMachineIsTakenApartAndTheNextOneTakesItsKernel()
    {
        SkipUnlessTheKernelAssemblyIsCurrent();
        var before = LinuxMachine.KernelReuse;
        for (int round = 1; round <= 2; round++)
        {
            var machine = BootedMachine.CreateOrSkip(o => o with { ExtraCommandLine = "kw.root=base" });
            await machine.StartAsync(TestContext.Current.CancellationToken);
            var result = await machine.ExecuteAsync("sh", ["-c", $"echo round {round}"], cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal($"round {round}\n", result.StandardOutput);
            Assert.False(machine.IsTornDown);
            await machine.DisposeAsync();
            Assert.True(machine.IsTornDown);
        }
        // The second machine took the first one's kernel, unless another test's machine took it first, which counts too
        Assert.True(LinuxMachine.KernelReuse.Reuses > before.Reuses, $"{before} -> {LinuxMachine.KernelReuse}");
    }

    /// <summary>
    /// A kernel loaded ahead of the first machine (<see cref="LinuxMachine.PreloadKernelAsync"/>) is the one that
    /// machine takes: nothing is loaded at its start.
    /// </summary>
    [Fact]
    public async Task AKernelLoadedAheadIsTakenByTheNextMachine()
    {
        SkipUnlessTheKernelAssemblyIsCurrent();
        var options = new LinuxMachineOptions { KernelPath = LinuxMachine.FindKernel(), MemoryMiB = 128, ExtraCommandLine = "kw.root=base" };
        var before = LinuxMachine.KernelReuse;
        await LinuxMachine.PreloadKernelAsync(options);
        // (loaded now, unless a machine of another test had handed one back: there is one waiting either way)
        Assert.True(LinuxMachine.KernelReuse.Pooled > 0 || LinuxMachine.KernelReuse.Reuses > before.Reuses, $"{before} -> {LinuxMachine.KernelReuse}");
        await using var machine = LinuxMachine.Create(options);
        await machine.StartAsync(TestContext.Current.CancellationToken);
        var result = await machine.ExecuteAsync("sh", ["-c", "echo ahead"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ahead\n", result.StandardOutput);
        Assert.True(LinuxMachine.KernelReuse.Reuses > before.Reuses, $"{before} -> {LinuxMachine.KernelReuse}");
        // A kernel that is not there is nothing to load, and no error: the machine's start says what is wrong
        await LinuxMachine.PreloadKernelAsync(new LinuxMachineOptions { KernelPath = Path.Combine(Path.GetTempPath(), "no-such-kernel.wasm") });
    }

    /// <summary>
    /// A secondary CPU idles in the kernel itself, in a wait on a word of its own that may have no timeout: the
    /// tear-down finds and wakes it instead of keeping the machine's memory.
    /// </summary>
    [Theory]
    [InlineData(2), InlineData(4), InlineData(8)]
    public async Task AnSmpMachineIsTakenApartWithItsIdleCpus(int cpus)
    {
        var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, ExtraCommandLine = "kw.root=base" });
        await machine.StartAsync(TestContext.Current.CancellationToken);
        var result = await machine.ExecuteAsync("nproc", cancellationToken: TestContext.Current.CancellationToken);
        Assert.SkipWhen(result.StandardOutput.Trim() == "1", "the kernel file carries no SMP kernel");
        Assert.Equal($"{cpus}", result.StandardOutput.Trim());
        await Task.Delay(500, TestContext.Current.CancellationToken); // the other CPUs go idle
        await machine.DisposeAsync();
        Assert.True(machine.IsTornDown);
    }

    /// <summary>The waits that a tear-down ends are its own machine's: another one of the process goes on, with its idle CPUs.</summary>
    [Fact]
    public async Task AnSmpMachineGoesOnWhileAnotherIsTakenApart()
    {
        LinuxMachine Create() => BootedMachine.CreateOrSkip(o => o with { Cpus = 4, ExtraCommandLine = "kw.root=base" });
        await using var stays = Create();
        await stays.StartAsync(TestContext.Current.CancellationToken);
        for (int round = 0; round < 3; round++)
        {
            var goes = Create();
            await goes.StartAsync(TestContext.Current.CancellationToken);
            await goes.ExecuteAsync("true", cancellationToken: TestContext.Current.CancellationToken);
            await Task.Delay(200, TestContext.Current.CancellationToken); // the CPUs of both go idle
            await goes.DisposeAsync();
            Assert.True(goes.IsTornDown);
            var result = await stays.ExecuteAsync("sh", ["-c", "for i in 1 2 3 4 5 6 7 8; do (echo $i | sed s/^/x/) & done; wait"], cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("x1 x2 x3 x4 x5 x6 x7 x8", string.Join(' ', result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order()));
        }
    }

    private static void SkipUnlessTheKernelAssemblyIsCurrent()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        var status = KernelAssembly.Check(Runtime.Wasm.WasmModule.Parse(File.ReadAllBytes(kernel)), KernelAssembly.GetPath(kernel));
        Assert.SkipWhen(status != KernelAssemblyStatus.Current, $"the saved kernel assembly is {status}: the kernel is compiled for each machine, and only loaded kernels are kept for the next one");
    }

    [Fact]
    public async Task StopBeforeStart()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        var result = await machine.StopAsync();
        Assert.Equal(Host.ExitKind.Stopped, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
    }
}
