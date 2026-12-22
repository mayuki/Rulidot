using System.Runtime.InteropServices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// The guest's code unchanged in a virtual machine of the host's hypervisor (<see cref="LinuxMachineOptions.Hypervisor"/>
/// on macOS on Apple silicon and on Windows on Arm; docs/guest-cpu-engine.md, The guest's code unchanged on macOS, and
/// on Windows on Arm). The kernel and its
/// programs are what they are on the engine's own ways of running them, whose output this is held against. Skipped
/// where the process can have no virtual machine: on macOS this test's executable is signed for one by the build; on
/// Windows another test's machine may have the one that a process can have at a time.
/// </summary>
public class UnchangedCodeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Arithmetic, floating point and strings; processes by the hundred, pipes between them, and signals; a program
    // that writes to its own memory after a fork; a file that is written, mapped and read again
    private static readonly string Work = BootedMachine.Script("""
        seq 1 20000 | awk '{ s += sqrt($1) * 1.5 / ($1 + 0.25); p = p * 1.0000001 + log($1) } END { printf "%.12f %.6e\n", s, p }'
        i=0; t=0; while [ $i -lt 300 ]; do t=$((t + $(echo $i | sed 's/$/0/'))); i=$((i+1)); done; echo $t
        for n in 1 2 3 4; do ( i=0; t=$n; while [ $i -lt 20000 ]; do i=$((i+1)); t=$(( (t * 31 + i) % 1000003 )); done; echo $n $t > /tmp/t$n ) & done
        wait; cat /tmp/t1 /tmp/t2 /tmp/t3 /tmp/t4
        seq 1 60000 | sort -rn | md5sum
        seq 1 60000 > /tmp/f; gzip -9 < /tmp/f | gunzip | cmp - /tmp/f && echo same
        sh -c 'trap "echo caught; exit 3" TERM; kill -TERM $$; echo not reached'; echo $?
        sh -c 'kill -SEGV $$'; echo $?
        """);

    private static async Task<(string Output, string Runner, IReadOnlyDictionary<string, long> Cpu)> RunAsync(Func<LinuxMachineOptions, LinuxMachineOptions> options)
    {
        await using var m = BootedMachine.CreateOrSkip(options);
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", Work], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(5) }, Token);
        Assert.True(r.ExitCode == 0, r.StandardError);
        return (r.StandardOutput, m.GuestCodeRunner, m.GuestCpuCounters!);
    }

    [Theory]
    [InlineData(GuestCpuHypervisorMode.Latency, 1)]
    [InlineData(GuestCpuHypervisorMode.Latency, 4)]
    [InlineData(GuestCpuHypervisorMode.Efficiency, 1)]
    [InlineData(GuestCpuHypervisorMode.Efficiency, 4)]
    public async Task ProgramsComputeWhatTheyDoWithoutAVirtualMachine(GuestCpuHypervisorMode mode, int cpus)
    {
        Assert.SkipUnless((OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()) && RuntimeInformation.ProcessArchitecture == Architecture.Arm64, "the guest's code runs unchanged on macOS on Apple silicon and on Windows on Arm");
        var unchanged = await RunAsync(o => o with { Hypervisor = GuestCpuHypervisor.Auto, HypervisorMode = mode, Cpus = cpus });
        Assert.SkipUnless(unchanged.Runner.Contains("unchanged in a virtual machine"), $"this process can have no virtual machine: {unchanged.Runner}");
        Assert.SkipWhen(OperatingSystem.IsWindows() && unchanged.Cpu["unchangedCpus"] == 0, "another machine of this process had the virtual machine");
        // Nothing is made of the guest's code (but for stretches on the engine's), and next to nothing is interpreted
        if (BootedMachine.MakesNoBlocks(unchanged.Runner)) Assert.Equal(0, unchanged.Cpu["blocks"]);
        Assert.True(unchanged.Cpu["instructionsInBlocks"] > 50_000_000, $"only {unchanged.Cpu["instructionsInBlocks"]:N0} ns of the guest's code");
        Assert.True(unchanged.Cpu["instructionsInterpreted"] * 10 < unchanged.Cpu["instructionsInBlocks"], $"{unchanged.Cpu["instructionsInterpreted"]:N0} instructions were interpreted");

        var asEver = await RunAsync(o => o with { Hypervisor = GuestCpuHypervisor.Off });
        Assert.DoesNotContain("virtual machine", asEver.Runner);
        Assert.Equal(asEver.Output, unchanged.Output);
        Assert.Contains("caught\n3\n139\n", unchanged.Output);
    }

    /// <summary>
    /// The same programs where the machine runs the engine's own code (Windows on x64): in the efficiency mode the code
    /// between the kernel's calls runs outside it, and what goes on longer goes on in it. (Here for the virtual machine
    /// too: the tests of a class run one after another, and Windows gives a process's memory to one at a time.)
    /// </summary>
    [Theory]
    [InlineData(GuestCpuHypervisorMode.Latency, 1)]
    [InlineData(GuestCpuHypervisorMode.Efficiency, 1)]
    [InlineData(GuestCpuHypervisorMode.Efficiency, 4)]
    public async Task ProgramsComputeWhatTheyDoWithTheEnginesCodeInAVirtualMachine(GuestCpuHypervisorMode mode, int cpus)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "the engine's code in a virtual machine of the Windows Hypervisor Platform");
        var inside = await RunAsync(o => o with { Hypervisor = GuestCpuHypervisor.Auto, HypervisorMode = mode, Cpus = cpus });
        Assert.SkipUnless(inside.Runner.Contains("in a virtual machine"), $"this process can have no virtual machine: {inside.Runner}");
        if (Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_STRETCH") is null)
            Assert.Equal(mode == GuestCpuHypervisorMode.Efficiency, inside.Runner.Contains("stretches"));

        var asEver = await RunAsync(o => o with { Hypervisor = GuestCpuHypervisor.Off });
        Assert.DoesNotContain("virtual machine", asEver.Runner);
        Assert.Equal(asEver.Output, inside.Output);
        Assert.Contains("caught\n3\n139\n", inside.Output);
    }
}
