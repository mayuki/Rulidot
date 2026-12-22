using Rulidroid;

namespace Rulidot.Desktop.Avalonia.Test;

public sealed class AndroidDeviceTests : AndroidImageFixture
{
    private AndroidDevices Store => new(AndroidAssets.OutputAt(_root.FullName));

    [Fact]
    public void NamedSessionsKeepTheirOwnDisksAndTestsNeverOpenThem()
    {
        var devices = Store;
        var saved = devices.Save(new AndroidDevice("Work").WithOptions(
            ["--adb", "--host-loopback=3000", "--memory=4096", "--snapshot", "--virgl"]));
        var launch = AndroidLauncher.Parse(["--device", "work"], devices);
        var assets = AndroidAssets.Resolve(launch, _root.FullName, _ => null, _root.FullName);
        var session = launch.SessionEnvironment(assets, null, "adbkey.pub");
        Assert.Equal(devices.Disk("Work"), session["DATA"]);
        Assert.Equal(saved.Revision.ToString("N"), session["DEVICE_REVISION"]);
        Assert.Equal("Work", session["DEVICE"]);
        Assert.Equal("4096", session["MEMORY_MIB"]);
        Assert.Equal("3000", session["HOST_LOOPBACK"]);
        Assert.Equal("1", session["NETWORK"]);
        Assert.Equal("1", session["VIRGL"]);
        Assert.Equal("1", session["SNAPSHOT"]);
        Assert.True(launch.Adb);
        Assert.Equal(0, launch.Device!.AdbPort);

        var cold = AndroidLauncher.Parse(["--cold-boot", "--device", "Work", "--network"], devices)
            .SessionEnvironment(assets, null, "adbkey.pub");
        Assert.Equal("1", cold["COLD_BOOT"]);
        Assert.Equal("1", cold["SNAPSHOT"]);
        Assert.Null(cold["HOST_LOOPBACK"]);
        Assert.Equal(saved, devices.Load("work"));

        var check = AndroidLauncher.Parse(["--live-test", "--device", "Work"], devices)
            .SessionEnvironment(assets, "captures", "adbkey.pub");
        Assert.Equal(Path.Combine("captures", "android17.img"), check["DATA"]);
        Assert.Null(check["DEVICE"]);
        Assert.Null(check["DEVICE_REVISION"]);
        var old = AndroidLauncher.Parse(["--persist"]).SessionEnvironment(assets, null, null);
        Assert.Equal(Path.Combine(assets.Output, "userdata", "android17.img"), old["DATA"]);
        Assert.Null(AndroidLauncher.Parse([]).SessionEnvironment(assets, null, null)["DATA"]);
    }

    [Fact]
    public void CopyIsSettingsOnlyAndDestructiveCommandsRequireAnExactTargetAndConfirmation()
    {
        var devices = Store;
        void Run(params string[] args) => devices.Execute(args, TextWriter.Null);
        Run("create", "端末A", "--network", "--snapshot", "--adb-port=5678");
        var disk = devices.Disk("端末a");
        foreach (string suffix in new[] { "", ".kwsnap", ".snap", ".keep" }) File.WriteAllText(disk + suffix, "A");
        Run("copy", "端末A", "B");
        Assert.Equal("Suspended", devices.List(Assert.Fail).Single(e => e.Profile.Name == "端末A").State);
        Assert.False(File.Exists(devices.Disk("B")));
        Assert.Equal(5678, devices.Load("b").AdbPort);
        Run("edit", "B", "--offline", "--no-adb", "--memory=3584");
        Assert.True(devices.Load("B").Snapshot);
        Assert.False(devices.Load("B").Network);
        Assert.Null(devices.Load("B").AdbPort);
        File.WriteAllText(devices.Disk("B"), "B");
        Assert.Throws<ArgumentException>(() => Run("delete", "端末A"));
        Assert.Throws<ArgumentException>(() => Run("reset", "端末A"));
        Assert.Equal("A", File.ReadAllText(disk));
        var beforeReset = devices.Load("端末A");
        Run("reset", "端末A", "--yes");
        Assert.Throws<IOException>(() => devices.Reset(beforeReset, true));
        foreach (var suffix in new[] { "", ".kwsnap", ".snap" }) Assert.False(File.Exists(disk + suffix));
        Assert.True(devices.Load("端末A").Network);
        Run("delete", "端末A", "--yes");
        Assert.Throws<IOException>(() => devices.Load("端末A"));
        Assert.Equal("A", File.ReadAllText(disk + ".keep"));
        Assert.Equal("B", File.ReadAllText(devices.Disk("B")));
    }

    [Fact]
    public void BrokenProfilesAndOrphanDisksCannotReplaceAnotherDevice()
    {
        var devices = Store;
        var good = devices.Save(new("デバイス"));
        var broken = devices.Save(new("Broken"));
        File.WriteAllText(Path.ChangeExtension(devices.Disk(broken.Name), ".json"), "{");
        var orphan = devices.Disk("Orphan");
        File.WriteAllText(orphan, "keep");
        Assert.Throws<IOException>(() => devices.Save(new("Orphan")));
        List<string> warnings = [];
        Assert.Equal(good, Assert.Single(devices.List(warnings.Add)).Profile);
        Assert.Single(warnings);
        Assert.Equal("keep", File.ReadAllText(orphan));
    }

    [Fact]
    public void LinkedDisksAreNeverOpenedOrErased()
    {
        if (OperatingSystem.IsWindows()) return; // Symbolic links may require developer mode.
        var devices = Store;
        var saved = devices.Save(new("Linked"));
        var other = devices.Disk("Other");
        File.WriteAllText(other, "original");
        File.CreateSymbolicLink(devices.Disk(saved.Name), other);
        Assert.Throws<IOException>(() => devices.Load(saved.Name));
        Assert.Throws<IOException>(() => devices.Reset(saved, true));
        Assert.Equal("original", File.ReadAllText(other));
    }

    [Fact]
    public void RunningDevicesAndStaleEditorsCannotOverwriteProfilesOrData()
    {
        var devices = Store;
        var first = devices.Save(new("Phone"));
        Assert.Throws<IOException>(() => devices.Save(new("phone")));
        var disk = devices.Disk(first.Name);
        File.WriteAllText(disk, "mine");
        using (AndroidDevices.LockDisk(disk))
        {
            Assert.Equal("In use", Assert.Single(devices.List(Assert.Fail)).State);
            Assert.Throws<IOException>(() => devices.Save(first));
            Assert.Throws<IOException>(() => devices.Reset(first, true));
            Assert.Throws<IOException>(() => AndroidDevices.LockDisk(disk));
        }
        var edited = devices.Save(first with { Snapshot = true });
        Assert.Throws<IOException>(() => devices.Save(first));
        Assert.Throws<IOException>(() => devices.Reset(first, false));
        Assert.Throws<IOException>(() => devices.CheckRevision(first.Name, first.Revision));
        Assert.Equal(edited, devices.Load(first.Name));
        Assert.Equal("mine", File.ReadAllText(disk));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("a\\b")]
    [InlineData("A:B")]
    [InlineData("--yes")]
    public void DeviceNamesNeverSelectPaths(string name) =>
        Assert.Throws<ArgumentException>(() => Store.Save(new(name)));

    [Theory]
    [InlineData("--memory=0")]
    [InlineData("--memory=3071")]
    [InlineData("--memory=4097")]
    [InlineData("--memory=9999999")]
    [InlineData("--adb-port=-1")]
    [InlineData("--adb-port=65536")]
    [InlineData("--host-loopback=")]
    [InlineData("--host-loopback=100000")]
    [InlineData("--unknown")]
    public void InvalidOptionsDoNotCreateADevice(string option)
    {
        Assert.Throws<ArgumentException>(() => Store.Execute(["create", "Test", option], TextWriter.Null));
        Assert.Empty(Store.List(Assert.Fail));
    }
}
