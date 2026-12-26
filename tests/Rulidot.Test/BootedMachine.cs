namespace Rulidot.Test;

/// <summary>
/// A machine booted to the shell prompt. Compiling and booting takes seconds, so a test class shares one.
/// Tests are skipped when there is no kernel (outside the repository, which carries it in kernel/).
/// </summary>
public sealed class BootedMachine : IAsyncLifetime
{
    public const string Prompt = "~ # ";
    public static readonly TimeSpan BootTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private LinuxMachine? _machine;

    public LinuxMachine Machine => _machine ?? throw new InvalidOperationException("the machine was not started");

    public static LinuxMachine CreateOrSkip(Func<LinuxMachineOptions, LinuxMachineOptions>? configure = null)
    {
        var options = new LinuxMachineOptions { KernelPath = TestKernels.FindOrSkip(), MemoryMiB = 128 };
        options = configure?.Invoke(options) ?? options;
        // (a kernel that is to be compiled when it starts)
        if (!options.UseKernelAssembly || !options.GuardedMemory) TestKernels.WasmOrSkip();
        return LinuxMachine.Create(options);
    }

    /// <summary>
    /// Whether the guest's code runs unchanged, in a virtual machine of the host's hypervisor (RULIDOT_HYPERVISOR on macOS
    /// and on Windows on Arm), and not code that the kernel's CPU engine makes of it: there are no blocks then.
    /// </summary>
    public static bool RunsUnchanged(LinuxMachine machine) => RunsUnchanged(machine.GuestCodeRunner);

    public static bool RunsUnchanged(string runner) => runner.StartsWith("the guest's code unchanged", StringComparison.Ordinal);

    /// <summary>
    /// Whether no blocks are made: the guest's code runs unchanged, and no stretch of it on the engine's code either
    /// (the efficiency mode on macOS with RULIDOT_CPU_HVF_STRETCH).
    /// </summary>
    public static bool MakesNoBlocks(string runner) => RunsUnchanged(runner) && !runner.Contains("stretches", StringComparison.Ordinal);

    public static async Task WaitForShellAsync(LinuxMachine machine)
        => await machine.WaitForConsoleOutputAsync(Prompt, BootTimeout, TestContext.Current.CancellationToken);

    /// <summary>
    /// A script of several lines for the guest's shell. The lines of a raw string end as the source file's do, CR LF
    /// in a checkout that converts them (Git on Windows), and the shell takes a CR for part of the line: of a command's
    /// last argument, or of the word that should end a here-document.
    /// </summary>
    public static string Script(string lines) => lines.ReplaceLineEndings("\n");

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) return; // each test skips itself
        _machine = CreateOrSkip();
        await _machine.StartAsync(TestContext.Current.CancellationToken);
        await WaitForShellAsync(_machine);
    }

    /// <summary>
    /// Runs a command and returns its output. The end marker is split by quotes so that the echoed input does not match it.
    /// </summary>
    public async Task<string> RunAsync(string command)
    {
        Assert.SkipWhen(_machine is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        Machine.SkipConsoleOutput();
        Machine.SendConsoleInput($"{command}; echo __DO\"\"NE__\r");
        string output = await Machine.WaitForConsoleOutputAsync("__DONE__", CommandTimeout, TestContext.Current.CancellationToken);
        await Machine.WaitForConsoleOutputAsync(Prompt, CommandTimeout, TestContext.Current.CancellationToken);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        if (_machine is not null) await _machine.DisposeAsync();
    }
}
