using Rulidot.Containers;

namespace Rulidot.Testcontainers;

/// <summary>How <see cref="RulidotTestcontainers.Start"/> runs Testcontainers' containers.</summary>
public sealed class RulidotTestcontainersOptions
{
    /// <summary>
    /// The engine: where images, containers and volumes are kept (<see cref="ContainerEngineOptions.StoreDirectory"/>;
    /// default <see cref="ContainerEngine.DefaultStoreDirectory"/>, <c>RULIDOT_CONTAINERS_DIR</c> or the store
    /// <c>rulic</c> uses, so images pulled once serve both), the kernel (<see cref="ContainerEngineOptions.KernelPath"/>;
    /// default <c>kernel/</c> beside the application, from the Rulidot.Kernel package), registries and their
    /// credentials.
    /// </summary>
    public ContainerEngineOptions Engine { get; set; } = new();

    /// <summary>
    /// Where the engine's and the Engine API's messages go (requests that failed, such as a pull a registry refused);
    /// default: nowhere. The kernel's precompilation, once per machine, is told on standard error unless
    /// <see cref="ContainerEngineOptions.PrecompileProgress"/> is set.
    /// </summary>
    public Action<string>? Log { get; set; }
}
