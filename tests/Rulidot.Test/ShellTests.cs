namespace Rulidot.Test;

/// <summary>Commands work in the BusyBox shell (the M4 exit criteria of the design document).</summary>
public class ShellTests(BootedMachine booted) : IClassFixture<BootedMachine>
{
    [Fact]
    public void KernelBannerIsAvailable()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        Assert.Equal(LinuxMachineState.Running, booted.Machine.State);
        Assert.StartsWith("Linux version 7.", booted.Machine.Banner);
        Assert.Contains("Run /init as init process", booted.Machine.ConsoleText);
    }

    [Fact]
    public async Task GuestInitSetsUpMountsAndStandardDescriptors()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        var result = await booted.Machine.ExecuteAsync("sh", ["-ec", BootedMachine.Script("""
            for dir in /dev /proc /sys /run /sys/fs/cgroup /dev/pts /dev/shm; do
                mountpoint -q "$dir"
            done
            test "$(stat -c %a /dev/shm)" = 1777
            test "$(stat -c %a /run/lock)" = 1777
            test "$(readlink /dev/fd)" = /proc/self/fd
            test "$(readlink /dev/stdin)" = /proc/self/fd/0
            test "$(readlink /dev/stdout)" = /proc/self/fd/1
            test "$(readlink /dev/stderr)" = /proc/self/fd/2
            """)], cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    [Fact]
    public async Task Uname()
    {
        string output = await booted.RunAsync("uname -a");
        Assert.Contains("Linux unkernel 7.", output);
        Assert.Contains("aarch64", output);
    }

    [Fact]
    public async Task ProcMeminfo()
    {
        string output = await booted.RunAsync("cat /proc/meminfo");
        Assert.Matches(@"MemTotal:\s+\d+ kB", output);
        Assert.Contains("MemFree:", output);
    }

    [Fact]
    public async Task Echo()
    {
        string output = await booted.RunAsync("echo hello from rulidot");
        Assert.Contains("\nhello from rulidot", output.Replace("\r", ""));
    }

    [Fact]
    public async Task PipesAndArithmetic()
    {
        string output = await booted.RunAsync("seq 1 100 | awk '{ s += $1 } END { print \"sum=\" s }'");
        Assert.Contains("sum=5050", output);
    }

    [Fact]
    public async Task CtrlCInterruptsAForegroundProcess()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "the kernel was not found (the repository's kernel/unkernel.cil.dll)");
        var machine = booted.Machine;
        machine.SkipConsoleOutput();
        machine.SendConsoleInput("sleep 1000\r");
        await machine.WaitForConsoleOutputAsync("sleep 1000", BootedMachine.CommandTimeout, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        machine.SendConsoleInput("\x03");
        await machine.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, TestContext.Current.CancellationToken);

        string output = await booted.RunAsync("echo status=$?");
        Assert.Contains("status=130", output); // 128 + SIGINT
    }
}
