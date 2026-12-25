using System.Runtime.Loader;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Test;

/// <summary>The assemblies that Rilica compiled (<see cref="SavedAssembly"/>): which are opened, and which are refused.</summary>
public class SavedAssemblyTests
{
    private static byte[] Description => new WasmModuleBuilder().Custom("small", [1, 2, 3]).Build();

    [Fact]
    public void AnAssemblyHoldsItsModule()
    {
        var saved = new TestAssembly(Description);
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-saved-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, saved.Build());
        var context = new AssemblyLoadContext("Rulidot.Test.File", isCollectible: true);
        try
        {
            // (from a file, as a kernel's is, and from a stream)
            var file = context.LoadFromAssemblyPath(path);
            foreach (var assembly in new[] { file, saved.Load() })
            {
                var module = SavedAssembly.OpenModule(assembly);
                Assert.NotNull(module);
                Assert.Equal([1, 2, 3], module.GetCustomSection("small")!.Data.ToArray());
                Assert.Equal(saved.Id, SavedAssembly.GetId(module));
                // The assembly it was opened from, or another load of the same: a machine's precompiled image is one
                Assert.Same(module, SavedAssembly.Load(module, assembly).Module);
                Assert.Same(file, SavedAssembly.Load(module, file).StateType.Assembly);
            }
        }
        finally
        {
            context.Unload();
            try { File.Delete(path); } catch (UnauthorizedAccessException) { /* Windows, until the context is collected */ }
        }
    }

    [Fact]
    public void AnotherAssemblyHoldsNone()
    {
        Assert.Null(SavedAssembly.OpenModule(typeof(SavedAssemblyTests).Assembly));
        var module = WasmModule.Open(Description);
        Assert.Throws<ArgumentException>(() => SavedAssembly.GetId(module));
    }

    [Fact]
    public void AnAssemblyThatThisRuntimeCannotRunIsRefused()
    {
        var module = SavedAssembly.OpenModule(new TestAssembly(Description).Load())!;
        Refused("no Wasm.State", typeof(SavedAssemblyTests).Assembly);
        Refused("another source of Rulidot.Runtime", new TestAssembly(Description) { RuntimeSourceHash = new string('0', 64) }.Load());
        Refused("not compiled from this module", new TestAssembly(Description) { Id = "another module" }.Load());
        Refused("not compiled for a guarded memory", new TestAssembly(Description) { GuardedMemory = false }.Load());
        Refused("which is not in it", new TestAssembly(Description) { StaticImports = "host=Host.Provider" }.Load());

        void Refused(string why, System.Reflection.Assembly assembly)
            => Assert.Contains(why, Assert.Throws<InvalidDataException>(() => SavedAssembly.Load(module, assembly)).Message);
    }

    [Fact]
    public void TheImportsThatAreMethodsOfTheAssemblyAreFoundInIt()
    {
        var compiled = new TestAssembly(Description) { StaticImports = "host=Host.Provider", ProviderType = "Host.Provider" }.Open();
        Assert.Equal(("host", compiled.StateType.Assembly.GetType("Host.Provider")), (Assert.Single(compiled.StaticImports).Key, compiled.StaticImports["host"]));
        Assert.Empty(new TestAssembly(Description).Open().StaticImports);
    }

    [Fact]
    public void AFileTellsWhatItIsWithoutBeingLoaded()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-saved-{Guid.NewGuid():N}.dll");
        try
        {
            File.WriteAllBytes(path, new TestAssembly(Description).Build());
            var info = SavedAssembly.ReadInfo(path);
            Assert.Equal(new SavedAssemblyInfo("a module", SavedAssembly.RuntimeSourceHash), info);
            Assert.True(info!.IsCurrent);
            File.WriteAllBytes(path, new TestAssembly(Description) { RuntimeSourceHash = "older" }.Build());
            info = SavedAssembly.ReadInfo(path);
            Assert.Equal("older", info!.RuntimeSourceHash);
            Assert.False(info.IsCurrent);

            File.WriteAllText(path, "not an assembly");
            Assert.Null(SavedAssembly.ReadInfo(path));
            Assert.Null(SavedAssembly.ReadInfo(typeof(SavedAssemblyTests).Assembly.Location));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheRuntimesSourceHashComesFromTheBuild()
    {
        // Set by the build from the source of Rulidot.Runtime, so that it is the same on every machine
        Assert.Matches("^[0-9a-f]{64}$", SavedAssembly.RuntimeSourceHash);
    }
}
