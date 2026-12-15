using Microsoft.Extensions.Configuration;
using Rulidot.Containers;

namespace Rulidot.Aspire.Hosting;

/// <summary>
/// How <c>UseRulidotContainers</c> runs an AppHost's containers. Read first from the configuration section
/// <c>Rulidot:Containers</c> (<c>Enabled</c>, <c>StoreDirectory</c>, <c>KernelPath</c>, <c>DockerCliDirectory</c>;
/// as environment variables <c>Rulidot__Containers__StoreDirectory</c> and so on), then given to the
/// <c>configure</c> callback.
/// </summary>
public sealed class RulidotContainersOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Rulidot:Containers";

    /// <summary>
    /// The engine: where images, containers and volumes are kept (<see cref="ContainerEngineOptions.StoreDirectory"/>;
    /// default <see cref="ContainerEngine.DefaultStoreDirectory"/>, the store <c>rulic</c> uses, so images pulled once
    /// serve both), the kernel (<see cref="ContainerEngineOptions.KernelPath"/>; default <c>kernel/</c> beside the
    /// AppHost, from the Rulidot.Kernel package), registries and their credentials.
    /// </summary>
    public ContainerEngineOptions Engine { get; set; } = new();

    /// <summary>
    /// The directory of the <c>docker</c> command DCP runs; default <c>rulidot/bin</c> beside the AppHost, where the
    /// package lays Rulidot's. It is put first on the <c>PATH</c> of DCP and of what DCP starts.
    /// </summary>
    public string? DockerCliDirectory { get; set; }

    /// <summary>How long a container DCP leaves running when the AppHost stops (a persistent one) has to stop before it is killed; default 10 s.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    internal static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetSection(SectionName)["Enabled"] is not { } enabled || !bool.TryParse(enabled, out bool value) || value;

    internal static RulidotContainersOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var options = new RulidotContainersOptions { DockerCliDirectory = NonEmpty(section["DockerCliDirectory"]) };
        if (NonEmpty(section["StoreDirectory"]) is { } store) options.Engine = options.Engine with { StoreDirectory = store };
        if (NonEmpty(section["KernelPath"]) is { } kernel) options.Engine = options.Engine with { KernelPath = kernel };
        return options;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
