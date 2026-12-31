// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Auditing;

/// <summary>
///     WebService audit actions and the record content they may carry. Values are stored only for image tags,
///     replica counts, compute profiles, internet access, hostnames and token names. Environment variables, connection and secret
///     references, raw tokens and Secret values are recorded at most by field name.
/// </summary>
internal static class WebServiceAudit
{
    public const string Namespace = "pole/web-service";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string Redeployed = Namespace + ".redeployed";
    public const string RolledBack = Namespace + ".rolled-back";
    public const string ImageTagChanged = Namespace + ".image-tag-changed";
    public const string SourceBuildPromoted = Namespace + ".source-build-promoted";
    public const string HostnameAdded = Namespace + ".hostname-added";
    public const string HostnameRemoved = Namespace + ".hostname-removed";
    public const string DeploymentTokenCreated = Namespace + ".deployment-token-created";
    public const string DeploymentTokenRevoked = Namespace + ".deployment-token-revoked";

    public const string ImageTagField = "image.tag";
    public const string ReplicasField = "replicas";
    public const string ComputeProfileField = "computeProfile";
    public const string MinReplicasField = "autoscaling.minReplicas";
    public const string MaxReplicasField = "autoscaling.maxReplicas";
    public const string InternetAccessField = "internetAccess";
    public const string HostnameField = "hostname";
    public const string TokenNameField = "tokenName";

    /// <summary>Subject type of a WebService's physical deployment on one deployment target.</summary>
    public const string DeploymentSubjectType = "pole/resource-deployment";

    public const string GitOpsSourceType = AuditSourceTypes.GitOps;
    public const string SourceBuildType = "pole/source-build-configuration";
    public const string DeploymentTokenType = "pole/web-service-deployment-token";

    private static readonly string[] ConfigurationFields =
    [
        ImageTagField, MinReplicasField, MaxReplicasField, ReplicasField, ComputeProfileField, InternetAccessField,
    ];

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            Readers(Created, ConfigurationFields),
            Readers(Updated, ConfigurationFields),
            Readers(DeletionRequested),
            Readers(Redeployed),
            Readers(RolledBack, ConfigurationFields),
            Readers(ImageTagChanged, ImageTagField),
            Readers(SourceBuildPromoted, ImageTagField),
            Readers(HostnameAdded, HostnameField),
            Readers(HostnameRemoved, HostnameField),
            Readers(DeploymentTokenCreated, TokenNameField),
            Readers(DeploymentTokenRevoked, TokenNameField),
        ]);

    public static AuditSubject Subject(WebService service) => new(
        WebServiceResourceDeployment.ResourceType.Value,
        service.Id,
        service.Name,
        service.ResourceGroupId);

    /// <summary>A WebService has one deployment, so the deployment has the name of the WebService.</summary>
    public static AuditSubject DeploymentSubject(WebService service, string deploymentId) => new(
        DeploymentSubjectType,
        deploymentId,
        service.Name,
        service.ResourceGroupId);

    public static AuditSubject TokenSubject(WebServiceDeploymentToken token) =>
        new(DeploymentTokenType, token.Id, token.Name, null);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    /// <summary>A source-build configuration; the requesting user is kept when the build had one.</summary>
    public static AuditActor SourceBuild(
        string configurationId,
        string buildJobId,
        string? userId,
        string? email) => new AuditAutomationActor(
        SourceBuildType,
        configurationId,
        buildJobId,
        string.IsNullOrWhiteSpace(userId)
            ? null
            : new AuditUserActor(userId, string.IsNullOrWhiteSpace(email) ? null : email));

    public static AuditActor DeploymentToken(string tokenId, string tokenName) =>
        new AuditCredentialActor(DeploymentTokenType, tokenId, tokenName);

    /// <summary>A record whose actor the command's scope supplies through <see cref="IActorTransaction" />.</summary>
    public static ActorAuditEntry Entry(
        WebService service,
        string actionId,
        IReadOnlyList<AuditChange>? changes = null) => new(actionId, [Subject(service)], changes ?? []);

    public static AppendTenantAuditRecordRequest Record(
        WebService service,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange>? changes = null,
        AuditSubject? secondary = null) => new(
        service.TenantId,
        actionId,
        actor,
        secondary is null ? [Subject(service)] : [Subject(service), secondary],
        changes ?? []);

    public static AppendTenantAuditRecordRequest DeploymentRecord(
        WebService service,
        string actionId,
        AuditActor actor,
        PlacementSummaryDto deployment,
        IReadOnlyList<AuditChange>? changes = null) => Record(
        service,
        actionId,
        actor,
        changes,
        DeploymentSubject(service, deployment.DeploymentId));

    /// <summary>Initial image tag, internet access, replica count and compute profile of a new WebService.</summary>
    public static IReadOnlyList<AuditChange> CreationChanges(
        WebService created,
        IReadOnlyCollection<(int Replicas, string ComputeProfile)> placements)
    {
        var changes = new List<AuditChange>();
        if (created.Spec.Image is ImageInfo image)
            changes.Add(AuditChange.WithValues(ImageTagField, null, image.Tag));
        if (created.Spec.InternetAccess)
            changes.Add(AuditChange.WithValues(InternetAccessField, null, Format(value: true)));

        changes.AddRange(PlacementChanges([], placements));
        return changes;
    }

    /// <summary>Changed configuration fields between two states of the same WebService.</summary>
    public static IReadOnlyList<AuditChange> ConfigurationChanges(WebService before, WebService after)
    {
        var changes = new List<AuditChange>();
        changes.AddRange(ImageChanges(before.Spec.Image, after.Spec.Image));
        var config = (Before: before.Spec.Config, After: after.Spec.Config);
        AddNamed(
            changes,
            "environmentVariables",
            !SameEntries(config.Before.EnvironmentVariables, config.After.EnvironmentVariables));
        AddNamed(
            changes,
            "connectionEnvironmentReferences",
            !SameEntries(config.Before.ConnectionEnvironmentReferences, config.After.ConnectionEnvironmentReferences));
        AddNamed(
            changes,
            "secretEnvironmentReferences",
            !SameEntries(config.Before.SecretEnvironmentReferences, config.After.SecretEnvironmentReferences));
        AddNamed(changes, "portMappings", !config.Before.PortMappings.SequenceEqual(config.After.PortMappings));
        changes.AddRange(AutoscalingChanges(before.Spec.Autoscaling, after.Spec.Autoscaling));
        AddNamed(changes, "probes", before.Spec.Probes != after.Spec.Probes);
        if (before.Spec.InternetAccess != after.Spec.InternetAccess)
            changes.Add(
                AuditChange.WithValues(
                    InternetAccessField,
                    Format(before.Spec.InternetAccess),
                    Format(after.Spec.InternetAccess)));
        AddNamed(changes, "metrics", before.Spec.Metrics != after.Spec.Metrics);
        AddNamed(changes, "command", before.Spec.Command != after.Spec.Command);
        AddNamed(changes, "args", before.Spec.Args != after.Spec.Args);
        AddNamed(changes, "userId", before.Spec.UserId != after.Spec.UserId);
        AddNamed(changes, "tags", !before.Tags.SetEquals(after.Tags));
        AddNamed(changes, "exposure", before.Exposure != after.Exposure);
        return changes;
    }

    /// <summary>Changed replica count and compute profile of one or more deployments.</summary>
    public static IReadOnlyList<AuditChange> PlacementChanges(
        IReadOnlyCollection<(int Replicas, string ComputeProfile)> before,
        IReadOnlyCollection<(int Replicas, string ComputeProfile)> after)
    {
        var changes = new List<AuditChange>();
        var replicas = (Before: Single(before.Select(item => Format(item.Replicas))),
            After: Single(after.Select(item => Format(item.Replicas))));
        if (replicas.Before != replicas.After)
            changes.Add(AuditChange.WithValues(ReplicasField, replicas.Before, replicas.After));

        var profiles = (Before: Single(before.Select(item => item.ComputeProfile)),
            After: Single(after.Select(item => item.ComputeProfile)));
        if (profiles.Before != profiles.After)
            changes.Add(AuditChange.WithValues(ComputeProfileField, profiles.Before, profiles.After));

        return changes;
    }

    /// <summary>The same changes for the release, so it never shows more than the audit record.</summary>
    public static ImmutableList<WebServiceReleaseChange> ReleaseChanges(IReadOnlyList<AuditChange> changes) =>
    [
        .. changes.Select(change => new WebServiceReleaseChange(
            change.Field,
            change.Values is { } values ? new WebServiceReleaseChangeValues(values.Before, values.After) : null)),
    ];

    public static (int Replicas, string ComputeProfile) Placement(PlacementSummaryDto placement) =>
        (placement.FixedReplicas, placement.Compute.DisplayName);

    private static string Format(bool value) => value ? "true" : "false";

    public static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<AuditChange> ImageChanges(WebServiceImage before, WebServiceImage after)
    {
        if (before == after)
            yield break;

        if (before is ImageInfo previous && after is ImageInfo next && previous with { Tag = next.Tag } == next)
            yield return AuditChange.WithValues(ImageTagField, previous.Tag, next.Tag);
        else
            yield return AuditChange.Named("image");
    }

    private static IEnumerable<AuditChange> AutoscalingChanges(AutoscalingSpec? before, AutoscalingSpec? after)
    {
        if (before?.MinReplicas != after?.MinReplicas)
            yield return AuditChange.WithValues(
                MinReplicasField,
                FormatOptional(before?.MinReplicas),
                FormatOptional(after?.MinReplicas));

        if (before?.MaxReplicas != after?.MaxReplicas)
            yield return AuditChange.WithValues(
                MaxReplicasField,
                FormatOptional(before?.MaxReplicas),
                FormatOptional(after?.MaxReplicas));

        if (before?.Metric != after?.Metric)
            yield return AuditChange.Named("autoscaling.metric");
    }

    private static void AddNamed(
        List<AuditChange> changes,
        string field,
        bool changed)
    {
        if (changed)
            changes.Add(AuditChange.Named(field));
    }

    /// <summary>Deployments with different values are summarized as a sorted list.</summary>
    private static string? Single(IEnumerable<string> values)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return distinct.Length == 0 ? null : string.Join(", ", distinct);
    }

    private static string? FormatOptional(int? value) => value is { } number ? Format(number) : null;

    private static bool SameEntries<T>(ImmutableDictionary<string, T> left, ImmutableDictionary<string, T> right) =>
        left.Count == right.Count && left.All(pair =>
            right.TryGetValue(pair.Key, out var value) && EqualityComparer<T>.Default.Equals(pair.Value, value));

    private static TenantAuditAction Readers(string id, params string[] valueFields) =>
        new(id, AuditVisibility.ResourceReaders, valueFields);
}
