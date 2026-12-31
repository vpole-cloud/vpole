// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Domain;

/// <summary>
///     A directed connection from a source resource to an endpoint of a destination resource. The endpoint and resource
///     IDs identify the declaration. The resolved placement is server-owned policy authority and remains available after
///     resource deletion. The connection belongs to both
///     resources' groups: <see cref="SourceResourceGroupId" /> and <see cref="DestinationResourceGroupId" /> are copied
///     from their registrations in the creation transaction and never change, so the connection is visible only to
///     callers who can read both groups and authorized only where both grant the permission.
/// </summary>
public sealed record ResourceConnection(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string Name,
    string SourceResourceTypeId,
    string SourceResourceId,
    string SourceResourceGroupId,
    string DestinationResourceTypeId,
    string DestinationResourceId,
    string DestinationResourceGroupId,
    string EndpointId,
    long Revision,
    long Generation,
    ResourceConnectionLifecycle Lifecycle
) : ITenantOwned
{
    public long ReferenceFence { get; init; }

    public bool IsCleanupComplete =>
        Lifecycle is DeletingResourceConnection deleting &&
        deleting.Targets.All(target => target.Status is CompletedConnectionCleanup);

    public ResourceConnection BeginDeletion(DateTime requestedAtUtc)
    {
        if (Lifecycle is DeletingResourceConnection)
            return this;

        return this with
        {
            Lifecycle = new DeletingResourceConnection(
                RequireUtc(requestedAtUtc, nameof(requestedAtUtc)),
                PendingCleanup()),
            Revision = checked(Revision + 1),
            Generation = checked(Generation + 1),
        };
    }

    /// <summary>
    ///     Closes the connection while the resource at one of its ends, or at both, is deleted but can still be restored.
    /// </summary>
    public ResourceConnection Suspend(
        ResourceTypeId resourceType,
        string resourceId,
        DateTime restorableUntilUtc)
    {
        var until = RequireUtc(restorableUntilUtc, nameof(restorableUntilUtc));
        var (source, destination) = EndsAt(resourceType, resourceId);
        return Lifecycle switch
        {
            DeletingResourceConnection => this,
            // The policies are closed already, so the generation of the desired policy stays.
            SuspendedResourceConnection suspended => this with
            {
                Lifecycle = suspended with
                {
                    SourceRestorableUntilUtc = source ? until : suspended.SourceRestorableUntilUtc,
                    DestinationRestorableUntilUtc = destination ? until : suspended.DestinationRestorableUntilUtc,
                },
                Revision = checked(Revision + 1),
            },
            ActiveResourceConnection => this with
            {
                Lifecycle = new SuspendedResourceConnection(
                    source ? until : null,
                    destination ? until : null,
                    PendingCleanup()),
                Revision = checked(Revision + 1),
                Generation = checked(Generation + 1),
            },
        };
    }

    /// <summary>The resource is back. The connection still has to be opened with <see cref="Resume" />.</summary>
    public ResourceConnection RestoreEnd(ResourceTypeId resourceType, string resourceId)
    {
        var suspended = RequireSuspended();
        var (source, destination) = EndsAt(resourceType, resourceId);
        return this with
        {
            Lifecycle = suspended with
            {
                SourceRestorableUntilUtc = source ? null : suspended.SourceRestorableUntilUtc,
                DestinationRestorableUntilUtc = destination ? null : suspended.DestinationRestorableUntilUtc,
            },
            Revision = checked(Revision + 1),
        };
    }

    /// <summary>Opens the connection again when both resources are there. Older acknowledgements cannot win.</summary>
    public ResourceConnection Resume(ConnectionTargetSnapshot resolvedTarget)
    {
        ArgumentNullException.ThrowIfNull(resolvedTarget);
        if (RequireSuspended().WaitsForRestore)
            throw new InvalidOperationException("A connection cannot be opened while one of its ends is deleted.");
        return Open(resolvedTarget);
    }

    // A provider may change a port while retaining the same endpoint ID. The connection
    // receives a new desired generation; older acknowledgements cannot win.
    public ResourceConnection RefreshResolvedTarget(ConnectionTargetSnapshot resolvedTarget)
    {
        ArgumentNullException.ThrowIfNull(resolvedTarget);
        if (Lifecycle is not ActiveResourceConnection)
            throw new InvalidOperationException("Only an active connection can be refreshed.");
        return Open(resolvedTarget);
    }

    private ResourceConnection Open(ConnectionTargetSnapshot resolvedTarget)
    {
        var copied = resolvedTarget.Copy();
        var retiring = PendingCleanup()
            .Where(target => target.Snapshot.PolicyLocation != copied.PolicyLocation)
            .ToImmutableList();

        return this with
        {
            Lifecycle = new ActiveResourceConnection(
                new ApplyConnectionTarget(copied, new PendingConnectionApply()),
                retiring),
            Revision = checked(Revision + 1),
            Generation = checked(Generation + 1),
        };
    }

    /// <summary>Every location where a policy of this connection can still exist, to be cleaned up.</summary>
    private ImmutableList<CleanupConnectionTarget> PendingCleanup() => (Lifecycle switch
        {
            ActiveResourceConnection active => active.RetiringTargets
                .Select(target => target.Snapshot)
                .Prepend(active.Target.Snapshot),
            SuspendedResourceConnection suspended => suspended.Targets.Select(target => target.Snapshot),
            DeletingResourceConnection deleting => deleting.Targets.Select(target => target.Snapshot),
        }).Select(snapshot => new CleanupConnectionTarget(snapshot, new PendingConnectionCleanup()))
        .ToImmutableList();

    private SuspendedResourceConnection RequireSuspended() => Lifecycle as SuspendedResourceConnection ??
        throw new InvalidOperationException("The connection is not suspended.");

    /// <summary>A resource can be both ends of its own connection.</summary>
    private (bool Source, bool Destination) EndsAt(ResourceTypeId resourceType, string resourceId)
    {
        var source = SourceResourceTypeId == resourceType.Value && SourceResourceId == resourceId;
        var destination = DestinationResourceTypeId == resourceType.Value && DestinationResourceId == resourceId;
        return source || destination
            ? (source, destination)
            : throw new ArgumentException("The connection does not start or end at this resource.", nameof(resourceId));
    }

    public ConnectionApplyOutcome RecordApplied(long expectedGeneration, DateTime appliedAtUtc) => ChangeApplyStatus(
        expectedGeneration,
        new AppliedConnectionApply(RequireUtc(appliedAtUtc, nameof(appliedAtUtc))));

    public ConnectionApplyOutcome RecordApplyFailure(
        long expectedGeneration,
        string reason,
        DateTime failedAtUtc) => ChangeApplyStatus(
        expectedGeneration,
        new FailedConnectionApply(RequireValue(reason, nameof(reason)), RequireUtc(failedAtUtc, nameof(failedAtUtc))));

    // A fresh policy read may reveal drift after an earlier successful apply.
    // Persistence must fence this transition by the exact observed revision.
    public ConnectionApplyOutcome RecordVerificationFailure(
        long expectedGeneration,
        string reason,
        DateTime failedAtUtc) => ChangeApplyStatus(
        expectedGeneration,
        new FailedConnectionApply(RequireValue(reason, nameof(reason)), RequireUtc(failedAtUtc, nameof(failedAtUtc))),
        allowAppliedDowngrade: true);

    public ConnectionCleanupOutcome RecordCleanupCompleted(
        ConnectionPolicyLocation location,
        long expectedGeneration,
        DateTime completedAtUtc) => ChangeCleanupStatus(
        location,
        expectedGeneration,
        new CompletedConnectionCleanup(RequireUtc(completedAtUtc, nameof(completedAtUtc))));

    public ConnectionCleanupOutcome RecordCleanupFailure(
        ConnectionPolicyLocation location,
        long expectedGeneration,
        string reason,
        DateTime failedAtUtc) => ChangeCleanupStatus(
        location,
        expectedGeneration,
        new FailedConnectionCleanup(
            RequireValue(reason, nameof(reason)),
            RequireUtc(failedAtUtc, nameof(failedAtUtc))));

    // A retired location remains cleanup authority after an earlier successful
    // delete. A later read can find an old in-flight write at that location.
    public ConnectionCleanupOutcome RecordCleanupVerificationFailure(
        ConnectionPolicyLocation location,
        long expectedGeneration,
        string reason,
        DateTime failedAtUtc) => ChangeCleanupStatus(
        location,
        expectedGeneration,
        new FailedConnectionCleanup(RequireValue(reason, nameof(reason)), RequireUtc(failedAtUtc, nameof(failedAtUtc))),
        allowCompletedDowngrade: true);

    private ConnectionApplyOutcome ChangeApplyStatus(
        long expectedGeneration,
        ConnectionApplyStatus status,
        bool allowAppliedDowngrade = false)
    {
        if (expectedGeneration != Generation)
            return new StaleConnectionApply();
        if (Lifecycle is not ActiveResourceConnection active)
            return new ConnectionNoLongerActive();
        if (active.Target.Status is AppliedConnectionApply && !allowAppliedDowngrade)
            return new ConnectionApplyAlreadyApplied();

        return new ConnectionApplyRecorded(
            this with
            {
                Lifecycle = active with { Target = active.Target with { Status = status } },
                Revision = checked(Revision + 1),
            });
    }

    private ConnectionCleanupOutcome ChangeCleanupStatus(
        ConnectionPolicyLocation location,
        long expectedGeneration,
        ConnectionCleanupStatus status,
        bool allowCompletedDowngrade = false)
    {
        if (expectedGeneration != Generation)
            return new StaleConnectionCleanup();
        if (Lifecycle is ActiveResourceConnection active && active.Target.Snapshot.PolicyLocation == location)
            return new CurrentConnectionPolicyLocation(location);

        var targets = Lifecycle switch
        {
            ActiveResourceConnection current => current.RetiringTargets,
            SuspendedResourceConnection suspended => suspended.Targets,
            DeletingResourceConnection deleting => deleting.Targets,
        };
        var existing = targets.FirstOrDefault(target => target.Snapshot.PolicyLocation == location);
        if (existing is null)
            return new UnknownConnectionCleanupTarget(location);
        if (existing.Status is CompletedConnectionCleanup && !allowCompletedDowngrade)
            return new ConnectionCleanupAlreadyCompleted();

        var updatedTargets = targets
            .Select(target => target.Snapshot.PolicyLocation == location ? target with { Status = status } : target)
            .ToImmutableList();
        return new ConnectionCleanupRecorded(
            this with
            {
                Lifecycle = Lifecycle switch
                {
                    ActiveResourceConnection current => current with
                    {
                        RetiringTargets = updatedTargets,
                    },
                    SuspendedResourceConnection suspended => suspended with
                    {
                        Targets = updatedTargets,
                    },
                    DeletingResourceConnection deleting => deleting with
                    {
                        Targets = updatedTargets,
                    },
                },
                Revision = checked(Revision + 1),
            });
    }

    internal static string RequireValue(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A value is required.", parameterName);

        return value.Trim();
    }

    internal static DateTime RequireUtc(DateTime value, string parameterName)
    {
        if (value.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The timestamp must be UTC.", parameterName);

        return value;
    }
}

public sealed record ConnectionSourcePlacement(
    string ResourceDeploymentId,
    string RuntimeCellId,
    string Namespace
);

// A connection owns one policy object at each destination location. A port or
// selector change at the same location replaces that object; a location change
// requires cleanup of the old object.
public sealed record ConnectionPolicyLocation(
    string TargetId,
    string DestinationRuntimeCellId,
    string DestinationNamespace
);

public sealed record ConnectionTargetSnapshot(
    string TargetId,
    string DestinationResourceDeploymentId,
    string DestinationRuntimeCellId,
    string DestinationNamespace,
    string DestinationServiceName,
    int DestinationServicePort,
    int DestinationPort,
    ConnectionSourcePlacement Source
)
{
    [BsonIgnore]
    public ConnectionPolicyLocation PolicyLocation => new(TargetId, DestinationRuntimeCellId, DestinationNamespace);

    public static ConnectionTargetSnapshot Create(
        string targetId,
        string destinationResourceDeploymentId,
        string destinationRuntimeCellId,
        string destinationNamespace,
        string destinationServiceName,
        int destinationServicePort,
        int destinationPort,
        ConnectionSourcePlacement source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = NetworkPort.Create(destinationServicePort);
        _ = NetworkPort.Create(destinationPort);

        return new ConnectionTargetSnapshot(
            ResourceConnection.RequireValue(targetId, nameof(targetId)),
            ResourceConnection.RequireValue(destinationResourceDeploymentId, nameof(destinationResourceDeploymentId)),
            ResourceConnection.RequireValue(destinationRuntimeCellId, nameof(destinationRuntimeCellId)),
            ResourceConnection.RequireValue(destinationNamespace, nameof(destinationNamespace)),
            ResourceConnection.RequireValue(destinationServiceName, nameof(destinationServiceName)),
            destinationServicePort,
            destinationPort,
            new ConnectionSourcePlacement(
                ResourceConnection.RequireValue(source.ResourceDeploymentId, nameof(source)),
                ResourceConnection.RequireValue(source.RuntimeCellId, nameof(source)),
                ResourceConnection.RequireValue(source.Namespace, nameof(source))));
    }

    /// <summary>Checks the values again, because a snapshot can also be built without <see cref="Create" />.</summary>
    internal ConnectionTargetSnapshot Copy() => Create(
        TargetId,
        DestinationResourceDeploymentId,
        DestinationRuntimeCellId,
        DestinationNamespace,
        DestinationServiceName,
        DestinationServicePort,
        DestinationPort,
        Source);
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(ActiveResourceConnection),
    typeof(SuspendedResourceConnection),
    typeof(DeletingResourceConnection))]
public closed record ResourceConnectionLifecycle;

/// <summary>
///     <paramref name="RetiringTargets" /> are earlier policy locations, not placements: they stay the authority to remove
///     what was written there.
/// </summary>
public sealed record ActiveResourceConnection(
    ApplyConnectionTarget Target,
    ImmutableList<CleanupConnectionTarget> RetiringTargets
) : ResourceConnectionLifecycle;

/// <summary>
///     The connection has no policy, because a resource at one of its ends is deleted, but it keeps its name and opens
///     again when that resource is restored. A date says until when an end can be restored; an end without one is there.
/// </summary>
public sealed record SuspendedResourceConnection(
    DateTime? SourceRestorableUntilUtc,
    DateTime? DestinationRestorableUntilUtc,
    ImmutableList<CleanupConnectionTarget> Targets
) : ResourceConnectionLifecycle
{
    [BsonIgnore]
    public bool WaitsForRestore => SourceRestorableUntilUtc is not null || DestinationRestorableUntilUtc is not null;
}

public sealed record DeletingResourceConnection(
    DateTime RequestedAtUtc,
    ImmutableList<CleanupConnectionTarget> Targets
) : ResourceConnectionLifecycle;

public sealed record ApplyConnectionTarget(
    ConnectionTargetSnapshot Snapshot,
    ConnectionApplyStatus Status
);

public sealed record CleanupConnectionTarget(
    ConnectionTargetSnapshot Snapshot,
    ConnectionCleanupStatus Status
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(PendingConnectionApply), typeof(AppliedConnectionApply), typeof(FailedConnectionApply))]
public closed record ConnectionApplyStatus;

public sealed record PendingConnectionApply : ConnectionApplyStatus;

public sealed record AppliedConnectionApply(
    DateTime AppliedAtUtc
) : ConnectionApplyStatus;

public sealed record FailedConnectionApply(
    string Reason,
    DateTime FailedAtUtc
) : ConnectionApplyStatus;

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(PendingConnectionCleanup), typeof(CompletedConnectionCleanup), typeof(FailedConnectionCleanup))]
public closed record ConnectionCleanupStatus;

public sealed record PendingConnectionCleanup : ConnectionCleanupStatus;

public sealed record CompletedConnectionCleanup(
    DateTime CompletedAtUtc
) : ConnectionCleanupStatus;

public sealed record FailedConnectionCleanup(
    string Reason,
    DateTime FailedAtUtc
) : ConnectionCleanupStatus;

public sealed record ConnectionApplyRecorded(
    ResourceConnection Connection
);

public sealed record StaleConnectionApply;

public sealed record ConnectionNoLongerActive;

public sealed record ConnectionApplyAlreadyApplied;

public union ConnectionApplyOutcome(
    ConnectionApplyRecorded,
    StaleConnectionApply,
    ConnectionNoLongerActive,
    ConnectionApplyAlreadyApplied);

public sealed record ConnectionCleanupRecorded(
    ResourceConnection Connection
);

public sealed record StaleConnectionCleanup;

public sealed record CurrentConnectionPolicyLocation(
    ConnectionPolicyLocation Location
);

public sealed record ConnectionCleanupAlreadyCompleted;

public sealed record UnknownConnectionCleanupTarget(
    ConnectionPolicyLocation Location
);

public union ConnectionCleanupOutcome(
    ConnectionCleanupRecorded,
    StaleConnectionCleanup,
    CurrentConnectionPolicyLocation,
    ConnectionCleanupAlreadyCompleted,
    UnknownConnectionCleanupTarget);

public static class ResourceConnectionFactory
{
    public static ResourceConnection Create(
        string id,
        string tenantId,
        string name,
        ResourceTypeId sourceResourceTypeId,
        string sourceResourceId,
        string sourceResourceGroupId,
        ResourceTypeId destinationResourceTypeId,
        string destinationResourceId,
        string destinationResourceGroupId,
        string endpointId,
        ConnectionTargetSnapshot resolvedTarget)
    {
        ArgumentNullException.ThrowIfNull(resolvedTarget);
        if (!ObjectId.TryParse(id, out _))
            throw new ArgumentException("Connection ID must be a Mongo ObjectId.", nameof(id));

        return new ResourceConnection(
            id,
            ResourceConnection.RequireValue(tenantId, nameof(tenantId)),
            ResourceConnectionName.Require(name),
            ResourceTypeId.Create(sourceResourceTypeId.Value).Value,
            ResourceConnection.RequireValue(sourceResourceId, nameof(sourceResourceId)),
            ResourceConnection.RequireValue(sourceResourceGroupId, nameof(sourceResourceGroupId)),
            ResourceTypeId.Create(destinationResourceTypeId.Value).Value,
            ResourceConnection.RequireValue(destinationResourceId, nameof(destinationResourceId)),
            ResourceConnection.RequireValue(destinationResourceGroupId, nameof(destinationResourceGroupId)),
            ResourceConnection.RequireValue(endpointId, nameof(endpointId)),
            Revision: 1,
            Generation: 1,
            Lifecycle: new ActiveResourceConnection(
                new ApplyConnectionTarget(resolvedTarget.Copy(), new PendingConnectionApply()),
                ImmutableList<CleanupConnectionTarget>.Empty));
    }
}
