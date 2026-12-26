using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace DartsStats.AppHost;

/// <summary>A presentation-only folder in the dashboard's Parameters tab.</summary>
internal sealed class DashboardParameterGroupResource(string name) : Resource(name);

internal static class DashboardParameterGroupExtensions
{
    internal static IResourceBuilder<DashboardParameterGroupResource> AddDashboardParameterGroup(
        this IDistributedApplicationBuilder builder,
        string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return builder
            .AddResource(new DashboardParameterGroupResource(name))
            .WithInitialState(new CustomResourceSnapshot
            {
                // Aspire 13.5 filters the Parameters tab by snapshot type, not CLR type.
                ResourceType = "Parameter",
                // A resolved state with no value keeps folder rows blank instead of showing "value not set".
                State = new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Info),
                IconName = "Folder",
                IconVariant = IconVariant.Regular,
                Properties = []
            })
            .ExcludeFromManifest();
    }
}
