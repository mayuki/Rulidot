using Rulidot.Devices;
using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public sealed class VirglSetupTests : AndroidImageFixture
{
    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    [InlineData("osx-arm64")]
    public void OnlyTheCurrentArchitectureIsRequested(string rid)
    {
        var gpu = new VirglSetup(_root.FullName, rid, null);
        var folder = Path.Combine(_root.FullName, "output folder");
        var command = gpu.Command(folder);
        Assert.False(command.UseShellExecute);
        Assert.Equal(_root.FullName, command.WorkingDirectory);
        if (rid == "osx-arm64")
        {
            Assert.Equal("/bin/bash", command.FileName);
            Assert.Equal([Path.Combine(_root.FullName, "eng", "build-virglrenderer-macos.sh"), folder],
                command.ArgumentList);
        }
        else
        {
            Assert.Equal("powershell.exe", Path.GetFileName(command.FileName));
            Assert.Equal(["-NoProfile", "-NonInteractive", "-File",
                Path.Combine(_root.FullName, "eng", "fetch-virglrenderer.ps1"), "-Rids", rid, "-OutputRoot", folder],
                command.ArgumentList);
        }
    }

    [Fact]
    public async Task CancelStopsAnActiveBuildAndCleansStaging()
    {
        Assert.SkipUnless(VirtioGpu.RendererRuntimeIdentifier == "osx-arm64", "Requires the macOS build script.");
        var gpu = new VirglSetup(_root.FullName, "osx-arm64", null);
        var script = Path.Combine(_root.CreateSubdirectory("eng").FullName, "build-virglrenderer-macos.sh");
        File.WriteAllText(script, """
            echo started > started
            exec /bin/sleep 20
            """);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var task = gpu.InstallAsync(stop.Token);
        while (!File.Exists(Path.Combine(_root.FullName, "started")) && !task.IsCompleted)
            await Task.Delay(10, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root.FullName, "artifacts", "virglrenderer")));
    }

    [Fact]
    public async Task FailedBuildLeavesNoLibraryAndRetryPublishesOnce()
    {
        Assert.SkipUnless(VirtioGpu.RendererRuntimeIdentifier == "osx-arm64", "Requires the macOS renderer file layout.");
        var gpu = new VirglSetup(_root.FullName, "osx-arm64", null);
        var token = TestContext.Current.CancellationToken;
        var script = Path.Combine(_root.CreateSubdirectory("eng").FullName, "build-virglrenderer-macos.sh");
        var directory = Path.Combine(_root.FullName, "artifacts", "virglrenderer", gpu.Rid);
        const string build = """
            set -eu
            echo run >> calls
            mkdir -p "$1/osx-arm64/licenses"
            echo licence > "$1/osx-arm64/licenses/fixture.txt"
            echo fixture > "$1/osx-arm64/libvirglrenderer.1.dylib"

            """;
        File.WriteAllText(script, build + "echo 'missing toolkit' >&2\nexit 1\n");
        var error = await Assert.ThrowsAsync<IOException>(() => gpu.InstallAsync(token));
        Assert.Contains("missing toolkit", error.Message);
        Assert.False(Directory.Exists(directory));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(directory)!, ".setup-*"));
        File.WriteAllText(script, build);
        await Task.WhenAll(gpu.InstallAsync(token), gpu.InstallAsync(token));
        Assert.NotNull(VirtioGpu.FindRenderer(directory));
        Assert.True(File.Exists(Path.Combine(directory, "licenses", "fixture.txt")));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_root.FullName, "calls")).Length);
    }
}
