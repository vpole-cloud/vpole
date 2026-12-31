// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// ReSharper disable MemberCanBePrivate.Global

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Request;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Application.Queries;

namespace Pole.Features.WebServices.Application.Common;

/// <param name="ConfigurationRevision">The version of the service: it moves when its configuration changes.</param>
public sealed record WebServiceDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    long ActiveRevision,
    long ConfigurationRevision,
    string Lifecycle,
    WebServiceSpecDto Spec,
    WebServiceExposureDto Exposure,
    PlacementSummaryDto? Placement,
    ImmutableHashSet<string> Tags,
    GitResourceStatus? GitOps = null
);

public sealed record WebServiceReleaseDto(
    string Id,
    long ResourceRevision,
    string Action,
    string Outcome,
    string? ActorUserId,
    string? ActorEmail,
    DateTime RequestedAtUtc,
    DateTime? CompletedAtUtc,
    string? FailureMessage,
    string? TraceId,
    string? CorrelationId,
    WebServiceReleaseProvenanceDto? Provenance,
    WebServiceReleaseDeploymentDto Deployment,
    WebServiceSpecDto Spec
);

public sealed record WebServiceReleaseDeploymentDto(
    string ResourceDeploymentId,
    long ResourceRevision,
    long DeploymentGeneration,
    string Outcome,
    DateTime? CompletedAtUtc,
    string? FailureCode,
    string? FailureMessage
);

public sealed record WebServiceReleaseHistoryDto(
    long ActiveRevision,
    PaginatedResponse<WebServiceReleaseDto> Releases
);

public sealed record WebServiceReleaseProvenanceDto(
    string Source,
    string? CommitSha,
    string? BuildUrl,
    string? ImageDigest,
    string? PreviousImageTag,
    string NewImageTag,
    string ActorType,
    string? DeploymentTokenId,
    string? DeploymentTokenName,
    string? BuildJobId = null,
    string? SourceRepositoryId = null,
    string? GitOpsSourceId = null,
    string? GitOpsRunId = null
);

public sealed record WebServiceDeploymentTokenDto(
    string Id,
    string Name,
    string TokenPrefix,
    ImmutableHashSet<string> AllowedOperations,
    DateTime CreatedAtUtc,
    string? CreatedByUserId,
    string? CreatedByEmail,
    DateTime? RevokedAtUtc,
    string? RevokedByUserId,
    DateTime? LastUsedAtUtc,
    string? LastUsedSource
);

public sealed record CreateWebServiceDeploymentTokenResponse(
    WebServiceDeploymentTokenDto Token,
    string RawToken
);

public sealed record WebServiceExposureDto(
    string Mode,
    string GeneratedHostnameLabelPrefix
);

public sealed record WebServiceSpecDto(
    ImageInfoDto? Image,
    WebServiceConfigDto Config,
    AutoscalingSpecDto? Autoscaling,
    ProbeSpecDto Probes,
    WebServiceImageAuthorityDto? ImageAuthority = null,
    bool InternetAccess = false,
    WebServiceMetricsDto? Metrics = null,
    ImmutableList<string>? Command = null,
    ImmutableList<string>? Args = null,
    int? UserId = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceMetricsDto(
    int Port,
    string Path = WebServiceMetrics.DefaultPath
);

public sealed record WebServiceImageAuthorityDto(
    string Mode,
    string? ConfigurationId,
    string? JobId,
    long? Generation,
    string? Digest
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AutoscalingSpecDto(
    int MinReplicas,
    int MaxReplicas,
    AutoscalingMetricDto Metric
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AutoscalingMetricDto(
    string Type,
    int TargetAverageUtilization
);

/// <summary>The checks of an instance. A check that is missing does not run.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProbeSpecDto(
    ProbeConfigDto? Startup = null,
    ProbeConfigDto? Liveness = null,
    ProbeConfigDto? Readiness = null
);

/// <summary>
///     One check, with exactly one of <paramref name="Http" />, <paramref name="Tcp" /> and <paramref name="Command" />.
///     They are fields and not subtypes, so that a refusal can name the check.
/// </summary>
/// <param name="Http">Succeeds when the application answers this request.</param>
/// <param name="Tcp">Succeeds when the application accepts a connection.</param>
/// <param name="Command">A program with its arguments that runs in the container, without a shell.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProbeConfigDto(
    int InitialDelaySeconds,
    int PeriodSeconds,
    int TimeoutSeconds,
    int FailureThreshold,
    int SuccessThreshold,
    HttpProbeDto? Http = null,
    TcpProbeDto? Tcp = null,
    ImmutableList<string>? Command = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HttpProbeDto(
    string Path,
    string Port
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TcpProbeDto(
    string Port
);

public sealed record WebServiceConfigDto
{
    public required ImmutableDictionary<string, string> EnvironmentVariables { get; init; }
    public required ImmutableList<PortMappingDto> PortMappings { get; init; }

    public ImmutableDictionary<string, ConnectionEnvironmentReferenceDto> ConnectionEnvironmentReferences { get; init; }
        = ImmutableDictionary<string, ConnectionEnvironmentReferenceDto>.Empty;

    public ImmutableDictionary<string, SecretEnvironmentReferenceDto> SecretEnvironmentReferences { get; init; }
        = ImmutableDictionary<string, SecretEnvironmentReferenceDto>.Empty;
}

/// <param name="Connection">The name of the connection. Null when it is gone or the caller may not read it.</param>
public sealed record ConnectionEnvironmentReferenceDto(
    string ConnectionId,
    string ValueKind,
    string? ConfigurationKey = null,
    string? Connection = null
);

/// <param name="Secret">The name of the Secret. Null when it is gone.</param>
public sealed record SecretEnvironmentReferenceDto(
    string SecretId,
    string Key,
    string? Secret = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PortMappingDto(
    int ServicePort,
    string TargetPort,
    string Protocol,
    string Name
);

public sealed record ImageInfoDto(
    string Server,
    string Name,
    string Tag
);

public static class WebServiceDtoExtensions
{
    public static WebServiceDto ToDto(
        this WebService webService,
        WebServiceReferenceNames names,
        PlacementSummaryDto? placement = null) => new(
        webService.Id,
        webService.Name,
        webService.ResourceGroupId,
        webService.IsolationScopeId,
        webService.ActiveRevision,
        webService.ConfigurationRevision,
        webService.Lifecycle switch
        {
            PreparedWebServiceLifecycle => "Prepared",
            AwaitingFirstArtifactWebServiceLifecycle => "AwaitingFirstArtifact",
            ActiveWebServiceLifecycle => "Active",
            DeletingWebServiceLifecycle => "Deleting",
        },
        webService.Spec.ToDto(names),
        webService.Exposure.ToDto(),
        placement,
        webService.Tags);

    public static WebServiceReleaseDto ToDto(this WebServiceRelease release, WebServiceReferenceNames names) => new(
        release.Id,
        release.ResourceRevision,
        release.Action.ToString(),
        release.Outcome.ToString(),
        release.ActorUserId,
        release.ActorEmail,
        release.RequestedAtUtc,
        release.CompletedAtUtc,
        release.FailureMessage,
        release.TraceId,
        release.CorrelationId,
        release.Provenance?.ToDto(),
        release.Deployment.ToDto(),
        release.Spec.ToDto(names));

    public static WebServiceReleaseDeploymentDto ToDto(this WebServiceReleaseDeployment deployment) => new(
        deployment.ResourceDeploymentId,
        deployment.ResourceRevision,
        deployment.DeploymentGeneration,
        deployment.Outcome.ToString(),
        deployment.CompletedAtUtc,
        deployment.FailureCode,
        deployment.FailureMessage);

    public static WebServiceReleaseProvenanceDto ToDto(this WebServiceReleaseProvenance provenance) => provenance switch
    {
        ExternalImageTagUpdateProvenance external => new WebServiceReleaseProvenanceDto(
            external.Source,
            external.CommitSha,
            external.BuildUrl,
            external.ImageDigest,
            external.PreviousImageTag,
            external.NewImageTag,
            external.ActorType,
            external.DeploymentTokenId,
            external.DeploymentTokenName),
        SourceBuildReleaseProvenance sourceBuild => new WebServiceReleaseProvenanceDto(
            "PoleSourceBuild",
            sourceBuild.CommitSha,
            null,
            sourceBuild.ImageDigest,
            sourceBuild.PreviousImageReference,
            sourceBuild.NewImageReference,
            "SourceBuild",
            null,
            null)
        {
            BuildJobId = sourceBuild.BuildJobId,
            SourceRepositoryId = sourceBuild.SourceRepositoryId,
        },
        GitOpsReleaseProvenance gitOps => new WebServiceReleaseProvenanceDto(
            "PoleGitOps",
            gitOps.CommitSha,
            null,
            null,
            gitOps.PreviousImageTag,
            gitOps.NewImageTag,
            "GitOps",
            null,
            null)
        {
            GitOpsSourceId = gitOps.SourceId,
            GitOpsRunId = gitOps.RunId,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(provenance), provenance, null),
    };

    public static WebServiceDeploymentTokenDto ToDto(this WebServiceDeploymentToken token) => new(
        token.Id,
        token.Name,
        token.TokenPrefix,
        token.AllowedOperations,
        token.CreatedAtUtc,
        token.CreatedByUserId,
        token.CreatedByEmail,
        token.RevokedAtUtc,
        token.RevokedByUserId,
        token.LastUsedAtUtc,
        token.LastUsedSource);

    public static WebServiceExposureDto ToDto(this WebServiceExposure exposure) => new(
        exposure.Mode.ToString(),
        exposure.GeneratedHostnameLabelPrefix);

    public static WebServiceSpecDto ToDto(this WebServiceSpec spec, WebServiceReferenceNames? names = null) => new(
        spec.Image.ResolvedImage?.ToDto(),
        spec.Config.ToDto(names),
        spec.Autoscaling?.ToDto(),
        spec.Probes.ToDto(),
        spec.Image switch
        {
            ImageInfo => new WebServiceImageAuthorityDto("Direct", null, null, null, null),
            UnboundSourceBuildImage => new WebServiceImageAuthorityDto("UnboundSourceBuild", null, null, null, null),
            PendingSourceBuildImage pending => new WebServiceImageAuthorityDto(
                "PendingSourceBuild",
                pending.ConfigurationId,
                null,
                null,
                null),
            DeliveredSourceBuildImage delivered => new WebServiceImageAuthorityDto(
                "DeliveredSourceBuild",
                delivered.ConfigurationId,
                delivered.JobId,
                delivered.Generation,
                delivered.Digest),
        },
        spec.InternetAccess,
        spec.Metrics?.ToDto(),
        spec.Command?.Values,
        spec.Args?.Values,
        spec.UserId);

    public static WebServiceMetricsDto ToDto(this WebServiceMetrics metrics) => new(metrics.Port, metrics.Path);

    public static AutoscalingSpecDto ToDto(this AutoscalingSpec autoscaling) => new(
        autoscaling.MinReplicas,
        autoscaling.MaxReplicas,
        autoscaling.Metric.ToDto());

    public static AutoscalingMetricDto ToDto(this AutoscalingMetric metric) => new(
        metric.Type,
        metric.TargetAverageUtilization);

    public static ProbeSpecDto ToDto(this ProbeSpec probes) => new(
        probes.Startup?.ToDto(),
        probes.Liveness?.ToDto(),
        probes.Readiness?.ToDto());

    public static ProbeConfigDto ToDto(this ProbeConfig probe)
    {
        var timing = new ProbeConfigDto(
            probe.InitialDelaySeconds,
            probe.PeriodSeconds,
            probe.TimeoutSeconds,
            probe.FailureThreshold,
            probe.SuccessThreshold);
        return probe.Action switch
        {
            HttpProbe http => timing with { Http = new HttpProbeDto(http.Path, http.Port) },
            TcpProbe tcp => timing with { Tcp = new TcpProbeDto(tcp.Port) },
            CommandProbe command => timing with { Command = command.Command.Values },
        };
    }

    public static WebServiceConfigDto ToDto(this WebServiceConfig config, WebServiceReferenceNames? names = null) =>
        new()
        {
            EnvironmentVariables = config.EnvironmentVariables,
            PortMappings = config.PortMappings
                .Select(pm => new PortMappingDto(pm.ServicePort, pm.TargetPort, pm.Protocol, pm.Name))
                .ToImmutableList(),
            ConnectionEnvironmentReferences = config.ConnectionEnvironmentReferences.ToImmutableDictionary(
                pair => pair.Key,
                pair => new ConnectionEnvironmentReferenceDto(
                    pair.Value.ConnectionId,
                    pair.Value.ValueKind,
                    pair.Value.ConfigurationKey,
                    names?.Connections.GetValueOrDefault(pair.Value.ConnectionId))),
            SecretEnvironmentReferences = config.SecretEnvironmentReferences.ToImmutableDictionary(
                pair => pair.Key,
                pair => new SecretEnvironmentReferenceDto(
                    pair.Value.SecretId,
                    pair.Value.Key,
                    names?.Secrets.GetValueOrDefault(pair.Value.SecretId))),
        };

    public static ImageInfoDto ToDto(this ImageInfo image) => new(image.Server, image.Name, image.Tag);

    public static WebServiceMetrics ToDomain(this WebServiceMetricsDto dto) => new(dto.Port, dto.Path);

    public static AutoscalingSpec ToDomain(this AutoscalingSpecDto dto) => new(
        dto.MinReplicas,
        dto.MaxReplicas,
        dto.Metric.ToDomain());

    public static AutoscalingMetric ToDomain(this AutoscalingMetricDto dto) => new(
        dto.Type,
        dto.TargetAverageUtilization);

    public static ProbeSpec ToDomain(this ProbeSpecDto dto) => new(
        dto.Startup?.ToDomain(),
        dto.Liveness?.ToDomain(),
        dto.Readiness?.ToDomain());

    /// <summary>For a probe that <see cref="Commands.WebServiceProbeConfigValidator" /> accepts.</summary>
    public static ProbeConfig ToDomain(this ProbeConfigDto dto) => new(
        dto switch
        {
            { Http: { } http } => new HttpProbe(http.Path, http.Port),
            { Tcp: { } tcp } => new TcpProbe(tcp.Port),
            { Command: { } command } => new CommandProbe(new ProcessArguments(command)),
            _ => throw new InvalidOperationException("A probe without a kind cannot pass its validation."),
        },
        dto.InitialDelaySeconds,
        dto.PeriodSeconds,
        dto.TimeoutSeconds,
        dto.FailureThreshold,
        dto.SuccessThreshold);
}

public sealed class WebServiceExposureModeJsonConverter : JsonStringEnumConverter<WebServiceExposureMode>
{
    public WebServiceExposureModeJsonConverter() : base(allowIntegerValues: false)
    {
    }
}
