using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidot.Test;

public class ManagedNetTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task Run(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-ec", command], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }

    [Fact]
    public async Task WithoutAHostDeviceTheDriverDoesNotCreateEth0()
    {
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions { MemoryMiB = 128 });
        await machine.StartAsync(Token);
        await Run(machine, "test ! -e /sys/class/net/eth0 && dmesg | grep -F 'rulidot-net: no host network'");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LinkCanRestartAndExchangePacketsAfterRestore(int cpus)
    {
        var options = new LinuxMachineOptions { Cpus = cpus, MemoryMiB = 128 };
        KernelSnapshot snapshot;
        using (var network = new NetStack())
        await using (var machine = LinuxMachine.Create(options with { Network = network }))
        {
            await machine.StartAsync(Token);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
            await Run(machine, """
                grep -F 'rulidot-net' /proc/interrupts
                ip link set eth0 down
                ip link set eth0 up
                ping -c 1 -W 3 10.0.2.2
                """);
            Assert.Equal(cpus, machine.CpusStarted);
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        using var next = new NetStack();
        await using var restored = LinuxMachine.Create(options with { Network = next, Restore = snapshot });
        await restored.StartAsync(Token);
        await Run(restored, "ping -c 1 -W 3 10.0.2.2");
        Assert.True(next.Statistics.FramesFromGuest > 0);
        Assert.True(next.Statistics.FramesToGuest > 0);
    }
}
