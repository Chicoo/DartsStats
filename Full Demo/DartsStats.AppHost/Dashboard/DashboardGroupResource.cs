using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace DartsStats.AppHost;

internal sealed class DashboardGroupResource(string name) : Resource(name);

internal static class DashboardGroupExtensions
{
    internal static IResourceBuilder<DashboardGroupResource> AddDashboardGroup(
        this IDistributedApplicationBuilder builder,
        string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        builder.Services.TryAddEventingSubscriber<DashboardGroupStatusSubscriber>();

        return builder
            .AddResource(new DashboardGroupResource(name))
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Group",
                State = new ResourceStateSnapshot("Group", KnownResourceStateStyles.Info),
                IconName = "Folder",
                IconVariant = IconVariant.Regular,
                Properties = []
            })
            .WithCommand("start-group", "Start group", async context =>
            {
                var model = context.Services.GetRequiredService<DistributedApplicationModel>();
                var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
                var commandService = context.Services.GetRequiredService<ResourceCommandService>();
                var group = model.Resources
                    .OfType<DashboardGroupResource>()
                    .Single(resource => resource.Name == context.ResourceName);

                return await DashboardGroupStartCommand.ExecuteAsync(
                    DashboardGroupResources.GetDirectChildren(model.Resources, group),
                    notifications,
                    commandService,
                    context.CancellationToken);
            }, new CommandOptions
            {
                Description = "Start direct group resources that are not already running or starting.",
                IconName = "Play",
                IconVariant = IconVariant.Regular,
                IsHighlighted = true
            })
            .ExcludeFromManifest();
    }
}

internal static class DashboardGroupResources
{
    internal static IResource[] GetDirectChildren(
        IEnumerable<IResource> resources,
        DashboardGroupResource group) =>
        resources.Where(resource => resource.Annotations
                .OfType<ResourceRelationshipAnnotation>()
                .Any(relationship => relationship.Type == "Parent" && ReferenceEquals(relationship.Resource, group)))
            .ToArray();
}

internal sealed class DashboardGroupStatusSubscriber(
    ResourceNotificationService notifications,
    IHostApplicationLifetime applicationLifetime) : IDistributedApplicationEventingSubscriber
{
    public Task SubscribeAsync(
        IDistributedApplicationEventing eventing,
        DistributedApplicationExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        var model = executionContext.Services.GetRequiredService<DistributedApplicationModel>();
        var groups = model.Resources.OfType<DashboardGroupResource>().ToArray();
        var childrenByGroup = groups.ToDictionary(
            group => group,
            group => DashboardGroupResources.GetDirectChildren(model.Resources, group));

        _ = WatchChildUpdatesAsync(childrenByGroup, applicationLifetime.ApplicationStopping);

        return Task.CompletedTask;
    }

    private async Task WatchChildUpdatesAsync(
        IReadOnlyDictionary<DashboardGroupResource, IResource[]> childrenByGroup,
        CancellationToken cancellationToken)
    {
        var snapshotsByChild = new Dictionary<IResource, CustomResourceSnapshot>();

        try
        {
            foreach (var group in childrenByGroup.Keys)
            {
                await notifications.PublishUpdateAsync(group, snapshot => snapshot with
                {
                    State = DashboardGroupStatusCalculator.Calculate([]).State
                });
            }

            await foreach (var update in notifications.WatchAsync(cancellationToken))
            {
                if (!childrenByGroup.Values.Any(children => children.Contains(update.Resource)))
                {
                    continue;
                }

                snapshotsByChild[update.Resource] = update.Snapshot;

                foreach (var (group, children) in childrenByGroup.Where(pair => pair.Value.Contains(update.Resource)))
                {
                    var status = DashboardGroupStatusCalculator.Calculate(
                        children.Select(child => snapshotsByChild.GetValueOrDefault(child)));

                    await notifications.PublishUpdateAsync(group, snapshot => snapshot with
                    {
                        State = status.State
                    });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // AppHost shutdown ends the update stream.
        }
    }
}

internal sealed record DashboardGroupStartSummary(
    int Started,
    int Skipped,
    IReadOnlyList<string> FailedResources);

internal static class DashboardGroupStartCommand
{
    internal static IResource[] GetStartCandidates(
        IEnumerable<IResource> resources,
        Func<IResource, CustomResourceSnapshot?> getSnapshot) =>
        resources.Where(resource => !IsActive(getSnapshot(resource))).ToArray();

    internal static async Task<ExecuteCommandResult> ExecuteAsync(
        IEnumerable<IResource> children,
        ResourceNotificationService notifications,
        ResourceCommandService commandService,
        CancellationToken cancellationToken)
    {
        var childResources = children as IResource[] ?? children.ToArray();

        CustomResourceSnapshot? GetSnapshot(IResource resource) =>
            notifications.TryGetCurrentState(resource.Name, out var resourceEvent)
                ? resourceEvent.Snapshot
                : null;

        var candidates = GetStartCandidates(childResources, GetSnapshot);
        var skipped = childResources.Length - candidates.Length;
        var outcomes = await Task.WhenAll(candidates.Select(resource => StartAsync(
            resource,
            GetSnapshot,
            commandService,
            cancellationToken)));

        var summary = new DashboardGroupStartSummary(
            outcomes.Count(outcome => outcome == StartOutcome.Started),
            skipped + outcomes.Count(outcome => outcome == StartOutcome.Skipped),
            candidates
                .Zip(outcomes)
                .Where(pair => pair.Second == StartOutcome.Failed)
                .Select(pair => pair.First.Name)
                .ToArray());

        return CreateResult(summary);
    }

    internal static ExecuteCommandResult CreateResult(DashboardGroupStartSummary summary)
    {
        var message = CreateMessage(summary);
        return summary.FailedResources.Count == 0
            ? CommandResults.Success(message)
            : CommandResults.Failure(message);
    }

    internal static string CreateMessage(DashboardGroupStartSummary summary)
    {
        if (summary.FailedResources.Count > 0)
        {
            return $"Started {summary.Started} resource(s); skipped {summary.Skipped} already active. " +
                $"Failed to start: {string.Join(", ", summary.FailedResources)}.";
        }

        return summary.Started == 0
            ? $"No resources needed starting; {summary.Skipped} already active."
            : $"Started {summary.Started} resource(s); skipped {summary.Skipped} already active.";
    }

    private static async Task<StartOutcome> StartAsync(
        IResource resource,
        Func<IResource, CustomResourceSnapshot?> getSnapshot,
        ResourceCommandService commandService,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await commandService.ExecuteCommandAsync(
                resource,
                KnownResourceCommands.StartCommand,
                cancellationToken);

            return result.Success
                ? StartOutcome.Started
                : IsActive(getSnapshot(resource))
                    ? StartOutcome.Skipped
                    : StartOutcome.Failed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return IsActive(getSnapshot(resource))
                ? StartOutcome.Skipped
                : StartOutcome.Failed;
        }
    }

    private static bool IsActive(CustomResourceSnapshot? snapshot) =>
        snapshot?.State?.Text == KnownResourceStates.Running ||
        snapshot?.State?.Text == KnownResourceStates.Starting;

    private enum StartOutcome
    {
        Started,
        Skipped,
        Failed
    }
}

internal sealed record DashboardGroupStatus(ResourceStateSnapshot State);

internal static class DashboardGroupStatusCalculator
{
    internal static DashboardGroupStatus Calculate(IEnumerable<CustomResourceSnapshot?> childSnapshots)
    {
        var snapshots = childSnapshots.Where(snapshot => snapshot is not null).Cast<CustomResourceSnapshot>().ToArray();

        if (snapshots.Any(IsFailure))
        {
            return new(new ResourceStateSnapshot("Failed", KnownResourceStateStyles.Error));
        }

        if (snapshots.Any(HasHealthWarning))
        {
            return new(new ResourceStateSnapshot("Unhealthy", KnownResourceStateStyles.Warn));
        }

        if (snapshots.Any(snapshot => snapshot.State?.Text == KnownResourceStates.Running))
        {
            return new(new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success));
        }

        return new(new ResourceStateSnapshot(KnownResourceStates.NotStarted, KnownResourceStateStyles.Info));
    }

    private static bool IsFailure(CustomResourceSnapshot snapshot) =>
        snapshot.State?.Text == KnownResourceStates.FailedToStart ||
        snapshot.State?.Text == KnownResourceStates.RuntimeUnhealthy ||
        snapshot.ExitCode is not null and not 0;

    private static bool HasHealthWarning(CustomResourceSnapshot snapshot) =>
        snapshot.HealthReports.Any(report => report.Status is HealthStatus.Unhealthy or HealthStatus.Degraded);
}
