// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Functions.Domain;

public sealed record FunctionApp(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string ResourceGroupId,
    FunctionPlacementIdentity Placement,
    string Name,
    string NormalizedName,
    string FunctionRoute,
    string? ActiveRevisionId,
    string? PendingRevisionId,
    int NextRevisionNumber,
    FunctionAppDesiredState DesiredState,
    FunctionAppStatus Status,
    FunctionQuotaAllocation AdmittedQuota,
    ImmutableHashSet<string> Tags,
    long PlanningFence,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc
) : IResourceGroupOwned
{
    /// <summary>
    ///     The number of the newest accepted revision, or 0 before the first one. It is the version of the app: every
    ///     accepted configuration of a user or Git adds a revision, while the progress of a revision, scaling, Git plans and
    ///     a deletion do not move it.
    /// </summary>
    [BsonIgnore]
    public int Revision => NextRevisionNumber - 1;
}

public sealed record FunctionPlacementIdentity(
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId
);

public enum FunctionAppDesiredState
{
    Enabled,
    Suspended,
    Deleting,
    Prepared,
}

public enum FunctionAppStatus
{
    Provisioning,
    Ready,
    Updating,
    Suspended,
    Failed,
    Deleting,
    Prepared,
}

public static class FunctionAppServing
{
    /// <summary>
    ///     An app with an active revision serves in these statuses. While an update provisions the next revision, the
    ///     active one keeps its traffic.
    /// </summary>
    public static readonly ImmutableArray<FunctionAppStatus> Statuses =
        [FunctionAppStatus.Ready, FunctionAppStatus.Updating];
}

public sealed record FunctionRevision(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string FunctionAppId,
    int RevisionNumber,
    FunctionRevisionSpec Spec,
    FunctionRevisionStatus Status,
    long PlanningFence,
    DateTimeOffset CreatedAtUtc
) : ITenantOwned
{
    /// <summary>How many failed checks in a row end the start of a revision.</summary>
    public const int StartChecks = 3;

    public const string StartRetriesExhausted = "start-retries-exhausted";

    /// <summary>
    ///     The created and the applied event can fail for the same reason at the same time. Checks come about five
    ///     minutes apart, so failures closer than this belong to one check.
    /// </summary>
    public static readonly TimeSpan SameStartCheck = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     How long after its replacement a revision still starts attempts of its waiting timer runs. This is the
    ///     longest allowed backoff, so every run that waits at the replacement gets its next attempt.
    /// </summary>
    public static readonly TimeSpan TimerAttemptsWhileDraining = TimeSpan.FromHours(24);

    public static FunctionRevision CreateProvisioning(
        string id,
        string tenantId,
        string functionAppId,
        int revisionNumber,
        FunctionRevisionSpec spec,
        DateTimeOffset createdAtUtc) => new(
        id,
        tenantId,
        functionAppId,
        revisionNumber,
        spec,
        new ProvisioningFunctionRevisionStatus(),
        PlanningFence: 0,
        createdAtUtc);

    public FunctionRevision MarkReady(DateTimeOffset readyAtUtc)
    {
        if (Status is not ProvisioningFunctionRevisionStatus)
            throw new InvalidOperationException(
                $"Cannot mark Function revision ready from status '{Status.GetType().Name}'.");
        return this with { Status = new ReadyFunctionRevisionStatus(readyAtUtc) };
    }

    public FunctionRevision Activate()
    {
        if (Status is not ReadyFunctionRevisionStatus ready)
            throw new InvalidOperationException(
                $"Cannot activate Function revision from status '{Status.GetType().Name}'.");
        return this with { Status = new ActiveFunctionRevisionStatus(ready.ReadyAtUtc) };
    }

    public FunctionRevision Drain(DateTimeOffset replacedAtUtc)
    {
        if (Status is not ActiveFunctionRevisionStatus active)
            throw new InvalidOperationException(
                $"Cannot drain Function revision from status '{Status.GetType().Name}'.");
        return this with { Status = new DrainingFunctionRevisionStatus(active.ReadyAtUtc, replacedAtUtc) };
    }

    public FunctionRevision Retire()
    {
        if (Status is not DrainingFunctionRevisionStatus draining)
            throw new InvalidOperationException(
                $"Cannot retire Function revision from status '{Status.GetType().Name}'.");
        return this with { Status = new RetiredFunctionRevisionStatus(draining.ReadyAtUtc) };
    }

    /// <summary>
    ///     Counts a check that a temporary error stopped. The revision keeps waiting for the next check, but the last
    ///     one of <see cref="StartChecks" /> fails it: while it waits, the app accepts no other update.
    /// </summary>
    public FunctionRevision RecordStartFailure(FunctionRevisionFailure failure, DateTimeOffset failedAtUtc)
    {
        if (Status is not ProvisioningFunctionRevisionStatus provisioning)
            throw new InvalidOperationException(
                $"Cannot record a failed start of a Function revision in status '{Status.GetType().Name}'.");

        var previous = provisioning.StartFailures;
        if (previous is not null && failedAtUtc - previous.LastFailedAtUtc < SameStartCheck)
            return this;

        var count = checked((previous?.Count ?? 0) + 1);
        return count >= StartChecks
            ? Fail(
                new FunctionRevisionFailure(
                    StartRetriesExhausted,
                    $"The revision could not start in {count} checks in a row. Last error: {failure.Message}",
                    Reason: null))
            : this with
            {
                Status = new ProvisioningFunctionRevisionStatus
                {
                    StartFailures = new FunctionRevisionStartFailures(count, failedAtUtc, failure),
                },
            };
    }

    public FunctionRevision Fail(FunctionRevisionFailure failure)
    {
        if (Status is not (ProvisioningFunctionRevisionStatus or ReadyFunctionRevisionStatus))
            throw new InvalidOperationException(
                $"Cannot fail Function revision from status '{Status.GetType().Name}'.");
        return this with { Status = new FailedFunctionRevisionStatus(failure) };
    }
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(ProvisioningFunctionRevisionStatus),
    typeof(ReadyFunctionRevisionStatus),
    typeof(ActiveFunctionRevisionStatus),
    typeof(DrainingFunctionRevisionStatus),
    typeof(RetiredFunctionRevisionStatus),
    typeof(FailedFunctionRevisionStatus))]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ProvisioningFunctionRevisionStatus), "provisioning")]
[JsonDerivedType(typeof(ReadyFunctionRevisionStatus), "ready")]
[JsonDerivedType(typeof(ActiveFunctionRevisionStatus), "active")]
[JsonDerivedType(typeof(DrainingFunctionRevisionStatus), "draining")]
[JsonDerivedType(typeof(RetiredFunctionRevisionStatus), "retired")]
[JsonDerivedType(typeof(FailedFunctionRevisionStatus), "failed")]
public abstract record FunctionRevisionStatus;

[BsonDiscriminator("provisioning")]
public sealed record ProvisioningFunctionRevisionStatus : FunctionRevisionStatus
{
    /// <summary>Set while the revision waits for another check after a temporary error.</summary>
    public FunctionRevisionStartFailures? StartFailures { get; init; }
}

public sealed record FunctionRevisionStartFailures(
    int Count,
    DateTimeOffset LastFailedAtUtc,
    FunctionRevisionFailure LastFailure
);

[BsonDiscriminator("ready")]
public sealed record ReadyFunctionRevisionStatus(
    DateTimeOffset ReadyAtUtc
) : FunctionRevisionStatus;

[BsonDiscriminator("active")]
public sealed record ActiveFunctionRevisionStatus(
    DateTimeOffset ReadyAtUtc
) : FunctionRevisionStatus;

/// <param name="DrainingSinceUtc">
///     When another revision replaced this one. Null if that happened before Pole stored the moment.
/// </param>
[BsonDiscriminator("draining")]
public sealed record DrainingFunctionRevisionStatus(
    DateTimeOffset ReadyAtUtc,
    DateTimeOffset? DrainingSinceUtc
) : FunctionRevisionStatus;

[BsonDiscriminator("retired")]
public sealed record RetiredFunctionRevisionStatus(
    DateTimeOffset ReadyAtUtc
) : FunctionRevisionStatus;

[BsonDiscriminator("failed")]
public sealed record FailedFunctionRevisionStatus(
    FunctionRevisionFailure Failure
) : FunctionRevisionStatus;

/// <param name="InternetAccess">Lets the pods of every revision open connections to public addresses.</param>
public sealed record FunctionRevisionSpec(
    FunctionImage Image,
    string RuntimeProtocolVersion,
    FunctionConfiguration Configuration,
    FunctionResources Resources,
    FunctionScalingPolicy Scaling,
    ImmutableList<FunctionHandlerSpec> Handlers,
    bool InternetAccess
);

public sealed record FunctionImage(
    string Server,
    string Name,
    string Tag,
    string? Digest,
    string? PullSecretName
)
{
    [BsonIgnore] public string Reference => Digest is null ? $"{Server}/{Name}:{Tag}" : $"{Server}/{Name}@{Digest}";
}

public sealed record FunctionConfiguration(
    ImmutableDictionary<string, string> EnvironmentVariables,
    ImmutableDictionary<string, FunctionSecretReference> SecretReferences
);

public sealed record FunctionSecretReference(
    [property: BsonRepresentation(BsonType.ObjectId)]
    string SecretId,
    string Key
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionResources(
    FunctionResourceValues Requests,
    FunctionResourceValues Limits
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionResourceValues(
    int CpuMillis,
    int MemoryMi
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionScalingPolicy(
    int MinInstances,
    int MaxInstances,
    int TargetConcurrencyPerInstance,
    int MaxConcurrencyPerInstance,
    int ScaleDownDelaySeconds,
    int ActivationTimeoutSeconds
)
{
    public const int MinimumActivationTimeoutSeconds = 1;
    public const int MaximumActivationTimeoutSeconds = 120;
}

public sealed record FunctionHandlerSpec(
    string Name,
    int MaxConcurrencyPerInstance,
    FunctionTriggerSpec Trigger
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(HttpFunctionTriggerSpec), typeof(TimerFunctionTriggerSpec))]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HttpFunctionTriggerSpec), "http")]
[JsonDerivedType(typeof(TimerFunctionTriggerSpec), "timer")]
public abstract record FunctionTriggerSpec(
    string TriggerId
);

[BsonDiscriminator("http")]
public sealed record HttpFunctionTriggerSpec(
    string TriggerId,
    string Route,
    ImmutableHashSet<string> Methods,
    FunctionExposure Exposure
) : FunctionTriggerSpec(TriggerId);

[BsonDiscriminator("timer")]
public sealed record TimerFunctionTriggerSpec(
    string TriggerId,
    string Cron,
    string TimeZone,
    TimerConcurrencyPolicy ConcurrencyPolicy,
    TimerMisfirePolicy MisfirePolicy,
    int ScheduleVersion,
    FunctionRetryPolicy Retry
) : FunctionTriggerSpec(TriggerId);

public enum FunctionExposure
{
    Internal,
    Public,
}

public enum TimerConcurrencyPolicy
{
    Allow,
    Forbid,
}

public enum TimerMisfirePolicy
{
    Skip,
    FireOnce,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionRetryPolicy(
    int MaxAttempts,
    ImmutableList<int> BackoffSeconds
);

/// <param name="Code">The step that failed.</param>
/// <param name="Message">What happened. The container of the function can write a part of it.</param>
/// <param name="Reason">
///     Why no instance became ready, in the words of Kubernetes, for example <c>ImagePullBackOff</c>. Null when it is not
///     known. Only vPole sets it.
/// </param>
public sealed record FunctionRevisionFailure(
    string Code,
    string Message,
    string? Reason
);

public sealed record FunctionRouteBinding(
    [property: BsonId] string NormalizedRoute,
    string TenantId,
    string FunctionAppId,
    ImmutableList<FunctionHttpRouteBinding> HttpRoutes,
    FunctionRouteBindingState State,
    string? ActiveRevisionId,
    int? ActiveRevisionNumber,
    long PlanningFence,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc
) : ITenantOwned;

public static class FunctionRouteBindingFactory
{
    public static FunctionRouteBinding Reserve(FunctionApp app, DateTimeOffset now) => new(
        app.FunctionRoute,
        app.TenantId,
        app.Id,
        [],
        FunctionRouteBindingState.Reserved,
        ActiveRevisionId: null,
        ActiveRevisionNumber: null,
        PlanningFence: 0,
        now,
        now);
}

public sealed record FunctionHttpRouteBinding(
    string TriggerId,
    string HandlerName,
    string HandlerRoute,
    ImmutableHashSet<string> Methods,
    FunctionExposure Exposure
);

public enum FunctionRouteBindingState
{
    Reserved,
    Active,
    Disabled,
}

public sealed record FunctionQuotaAllocation(
    long FunctionAppCount,
    long TotalCpuMillis,
    long TotalMemoryMi,
    long WorkloadInstances
)
{
    /// <summary>A prepared app counts as one app and runs nothing.</summary>
    public static FunctionQuotaAllocation Prepared { get; } = new(1, 0, 0, 0);

    public static FunctionQuotaAllocation FromRevision(FunctionRevisionSpec spec) => new(
        1,
        checked((long)spec.Resources.Requests.CpuMillis * spec.Scaling.MaxInstances),
        checked((long)spec.Resources.Requests.MemoryMi * spec.Scaling.MaxInstances),
        spec.Scaling.MaxInstances);

    public static FunctionQuotaAllocation Peak(FunctionQuotaAllocation first, FunctionQuotaAllocation second) => new(
        Math.Max(first.FunctionAppCount, second.FunctionAppCount),
        Math.Max(first.TotalCpuMillis, second.TotalCpuMillis),
        Math.Max(first.TotalMemoryMi, second.TotalMemoryMi),
        Math.Max(first.WorkloadInstances, second.WorkloadInstances));
}

public static class FunctionAppFactory
{
    public static CreateOptions DefaultCreateOptions =>
        new(ObjectId.GenerateNewId().ToString(), ObjectId.GenerateNewId().ToString());

    public static CreateResult Create(
        string tenantId,
        string resourceGroupId,
        FunctionPlacementIdentity placement,
        string name,
        string functionRoute,
        FunctionRevisionSpecInput spec,
        ImmutableHashSet<string> tags,
        DateTimeOffset now,
        CreateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        options ??= DefaultCreateOptions;
        var functionAppId = options.FunctionAppId;
        var revisionId = options.RevisionId;
        var normalizedRoute = NormalizeRoute(functionRoute);
        var revisionSpec = spec.ToRevisionSpec() with
        {
            Handlers = spec.Handlers
                .Select(handler => handler with
                {
                    Trigger = handler.Trigger switch
                    {
                        HttpFunctionTriggerSpec http => http with
                        {
                            TriggerId = Guid.NewGuid().ToString("N"),
                        },
                        TimerFunctionTriggerSpec timer => timer with
                        {
                            TriggerId = Guid.NewGuid().ToString("N"),
                            ScheduleVersion = 1,
                        },
                        _ => throw new InvalidOperationException("Unknown Function trigger spec."),
                    },
                })
                .ToImmutableList(),
        };
        var app = new FunctionApp(
            functionAppId,
            tenantId,
            resourceGroupId,
            placement,
            name,
            name.Trim().ToLowerInvariant(),
            normalizedRoute,
            ActiveRevisionId: null,
            PendingRevisionId: revisionId,
            NextRevisionNumber: 2,
            FunctionAppDesiredState.Enabled,
            FunctionAppStatus.Provisioning,
            FunctionQuotaAllocation.FromRevision(revisionSpec),
            tags,
            PlanningFence: 0,
            now,
            now);
        var revision = FunctionRevision.CreateProvisioning(
            revisionId,
            tenantId,
            functionAppId,
            revisionNumber: 1,
            revisionSpec,
            now);
        var binding = FunctionRouteBindingFactory.Reserve(app, now);
        return new CreateResult(app, revision, binding);
    }

    public static FunctionApp CreatePrepared(
        string tenantId,
        string resourceGroupId,
        FunctionPlacementIdentity placement,
        string name,
        string functionRoute,
        DateTimeOffset now,
        CreateOptions options) => new(
        options.FunctionAppId,
        tenantId,
        resourceGroupId,
        placement,
        name,
        name.Trim().ToLowerInvariant(),
        NormalizeRoute(functionRoute),
        ActiveRevisionId: null,
        PendingRevisionId: null,
        NextRevisionNumber: 1,
        FunctionAppDesiredState.Prepared,
        FunctionAppStatus.Prepared,
        FunctionQuotaAllocation.Prepared,
        ImmutableHashSet<string>.Empty,
        PlanningFence: 0,
        now,
        now);

    public static string NormalizeRoute(string route) => route.Trim().Trim('/').ToLowerInvariant();

    public sealed record CreateOptions(
        string FunctionAppId,
        string RevisionId
    );

    public sealed record CreateResult(
        FunctionApp FunctionApp,
        FunctionRevision Revision,
        FunctionRouteBinding RouteBinding
    );
}

public sealed record FunctionRevisionSpecInput(
    FunctionImage Image,
    string RuntimeProtocolVersion,
    FunctionConfiguration Configuration,
    FunctionResources Resources,
    FunctionScalingPolicy Scaling,
    ImmutableList<FunctionHandlerSpec> Handlers,
    bool InternetAccess
)
{
    public FunctionRevisionSpec ToRevisionSpec() => new(
        Image,
        RuntimeProtocolVersion,
        Configuration,
        Resources,
        Scaling,
        Handlers,
        InternetAccess);
}
