using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rulidot.Aspire.Hosting;

namespace Aspire.Hosting;

/// <summary>Aspire on Rulidot: an AppHost's containers in Linux micro-VMs on .NET, with no Docker.</summary>
public static class RulidotContainersBuilderExtensions
{
    /// <summary>
    /// Runs the app's containers on Rulidot: its container engine and Docker Engine API start in the AppHost's process
    /// before Aspire's orchestrator (DCP), which is given Rulidot's <c>docker</c> as its container runtime, and stop
    /// after DCP has removed its containers. Nothing else is needed (no Docker, no daemon); images are linux/arm64.
    /// </summary>
    /// <remarks>
    /// Only in run mode (<c>aspire run</c>, <c>dotnet run</c>, tests): publishing is left as it is. Turned off by the
    /// configuration <c>Rulidot:Containers:Enabled=false</c> (<c>--Rulidot:Containers:Enabled=false</c>, or
    /// <c>Rulidot__Containers__Enabled=false</c> in the environment), so that the same AppHost can run on Docker.
    /// It sets DCP's container runtime to <c>docker</c>, turns off Aspire's container tunnel (it builds an image) and
    /// has the AppHost wait for DCP's clean-up when it stops (<c>DcpPublisher:WaitForResourceCleanup</c>).
    /// </remarks>
    /// <param name="builder">The AppHost's builder.</param>
    /// <param name="configure">Changes the options read from the configuration (<see cref="RulidotContainersOptions.SectionName"/>).</param>
    public static IDistributedApplicationBuilder UseRulidotContainers(this IDistributedApplicationBuilder builder, Action<RulidotContainersOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!builder.ExecutionContext.IsRunMode || !RulidotContainersOptions.IsEnabled(builder.Configuration)) return builder;

        // Called again: the same runtime, with the options changed
        if (builder.Services.FirstOrDefault(d => d.ServiceType == typeof(RulidotContainersOptions))?.ImplementationInstance is RulidotContainersOptions existing)
        {
            configure?.Invoke(existing);
            return builder;
        }

        var options = RulidotContainersOptions.FromConfiguration(builder.Configuration);
        configure?.Invoke(options);

        // Read by DCP's options (ConfigureDefaultDcpOptions) when they are first resolved, after the app is built
        builder.Configuration["DcpPublisher:ContainerRuntime"] = "docker";
        builder.Configuration["ASPIRE_ENABLE_CONTAINER_TUNNEL"] = "false";
        builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new RulidotContainerRuntime(options, sp.GetRequiredService<ILogger<RulidotContainerRuntime>>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RulidotContainerRuntime>());
        builder.Eventing.Subscribe<BeforeStartEvent>((e, cancellationToken) => e.Services.GetRequiredService<RulidotContainerRuntime>().StartRuntimeAsync(cancellationToken));
        return builder;
    }
}
