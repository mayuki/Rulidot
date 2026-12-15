using Rulidot.Containers.Registry;
using Rulidot.Containers.Test;
using Rulidot.Testcontainers.Test;

// The tests are in one class, so they run one after another on the process's session
[assembly: AssemblyFixture(typeof(TestStore))]

namespace Rulidot.Testcontainers
{
    // The options of the package's module initializer (RulidotTestcontainersStartup.g.cs): a store of the tests' own and
    // the registry in memory
    internal static partial class RulidotTestcontainersStartup
    {
        static partial void Configure(RulidotTestcontainersOptions options)
        {
            options.Engine = options.Engine with
            {
                StoreDirectory = TestStore.Directory,
                HttpClient = TestStore.Registry.CreateClient(),
                Credentials = new NoCredentials(),
            };
            options.Log = TestStore.Log.Enqueue;
        }
    }
}

namespace Rulidot.Testcontainers.Test
{
    /// <summary>The store and registry of the process's session; the session is stopped and the store removed after the tests.</summary>
    public sealed class TestStore : IAsyncDisposable
    {
        public static string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("rulidot-testcontainers-test-").FullName;

        internal static FakeRegistry Registry { get; } = new();

        public static System.Collections.Concurrent.ConcurrentQueue<string> Log { get; } = new();

        public ValueTask DisposeAsync()
        {
            RulidotTestcontainers.Stop();
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
            return ValueTask.CompletedTask;
        }
    }
}
