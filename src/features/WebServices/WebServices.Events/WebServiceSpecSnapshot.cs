// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Pole.Features.WebServices.Events;

public sealed record WebServiceSpecSnapshot(
    WebServiceImageSnapshot Image,
    WebServiceConfigSnapshot Config,
    AutoscalingSpecSnapshot? Autoscaling,
    WebServiceProbeSpecSnapshot Probes,
    bool InternetAccess = false,
    WebServiceMetricsSnapshot? Metrics = null,
    ImmutableList<string>? Command = null,
    ImmutableList<string>? Args = null,
    int? UserId = null
);

public sealed record WebServiceMetricsSnapshot(
    int Port,
    string Path
);

public sealed record WebServiceProbeSpecSnapshot(
    WebServiceProbeConfigSnapshot? Startup,
    WebServiceProbeConfigSnapshot? Liveness,
    WebServiceProbeConfigSnapshot? Readiness
);

/// <summary>Has exactly one of the three kinds.</summary>
public sealed record WebServiceProbeConfigSnapshot(
    int InitialDelaySeconds,
    int PeriodSeconds,
    int TimeoutSeconds,
    int FailureThreshold,
    int SuccessThreshold,
    WebServiceHttpProbeSnapshot? Http = null,
    WebServiceTcpProbeSnapshot? Tcp = null,
    ImmutableList<string>? Command = null
);

public sealed record WebServiceHttpProbeSnapshot(
    string Path,
    string Port
);

public sealed record WebServiceTcpProbeSnapshot(
    string Port
);

public sealed record AutoscalingSpecSnapshot(
    int MinReplicas,
    int MaxReplicas,
    AutoscalingMetricSnapshot Metric
);

public sealed record AutoscalingMetricSnapshot(
    string Type,
    int TargetAverageUtilization
);

public sealed record WebServiceConfigSnapshot(
    ImmutableDictionary<string, string> EnvironmentVariables,
    ImmutableList<PortMappingSnapshot> PortMappings
)
{
    public ImmutableDictionary<string, ConnectionEnvironmentReferenceSnapshot>
        ConnectionEnvironmentReferences { get; init; }
        = ImmutableDictionary<string, ConnectionEnvironmentReferenceSnapshot>.Empty;

    public ImmutableDictionary<string, SecretEnvironmentReferenceSnapshot> SecretEnvironmentReferences { get; init; }
        = ImmutableDictionary<string, SecretEnvironmentReferenceSnapshot>.Empty;
}

public sealed record ConnectionEnvironmentReferenceSnapshot(
    string ConnectionId,
    string ValueKind,
    string? ConfigurationKey = null
);

public sealed record SecretEnvironmentReferenceSnapshot(
    string SecretId,
    string Key
);

public sealed record PortMappingSnapshot(
    int ServicePort,
    string TargetPort,
    string Protocol,
    string Name
);

public sealed record WebServiceImageInfoSnapshot(
    string Server,
    string Name,
    string Tag = "latest",
    string? SecretName = null
) : WebServiceImageSnapshot
{
    public string FullImageName => $"{Server}/{Name}:{Tag}";
}
