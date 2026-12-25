// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     The name and IDs that the OpenTelemetry SDK of a user application adds to its telemetry. They are defaults for the
///     application, not proof of its identity: the application can send any other values.
/// </summary>
public sealed record WorkloadTelemetryIdentity(
    string ServiceName,
    string TenantId,
    string ResourceGroupId,
    string ResourceId,
    string ResourceDeploymentId
)
{
    public const string ServiceNameVariable = "OTEL_SERVICE_NAME";
    public const string ResourceAttributesVariable = "OTEL_RESOURCE_ATTRIBUTES";

    /// <summary>
    ///     The variables that the user has not set. They hold nothing about a release, because a new value restarts the
    ///     pods.
    /// </summary>
    /// <param name="values">Variables that the user set to a plain value.</param>
    /// <param name="references">Names of variables that the user takes from a Secret or a connection.</param>
    public IReadOnlyList<V1EnvVar> ToEnvironment(
        IReadOnlyDictionary<string, string> values,
        IEnumerable<string> references)
    {
        var names = values.Keys.Concat(references).ToHashSet(StringComparer.Ordinal);
        var environment = new List<V1EnvVar>();
        // An SDK prefers OTEL_SERVICE_NAME, so the default would hide a name that the user gave as an attribute.
        if (!names.Contains(ServiceNameVariable) &&
            !NamesService(values.GetValueOrDefault(ResourceAttributesVariable)))
            environment.Add(new V1EnvVar { Name = ServiceNameVariable, Value = ServiceName });
        if (!names.Contains(ResourceAttributesVariable))
            environment.Add(new V1EnvVar { Name = ResourceAttributesVariable, Value = ResourceAttributes() });
        return environment;
    }

    private static bool NamesService(string? attributes) => attributes is not null && attributes.Split(',')
        .Any(attribute => attribute.Split('=', 2)[0].Trim() == "service.name");

    /// <summary>IDs need no escaping in the <c>key=value,key=value</c> format of the variable.</summary>
    private string ResourceAttributes() => string.Join(
        ',',
        $"vpole.tenant.id={TenantId}",
        $"vpole.resource_group.id={ResourceGroupId}",
        $"vpole.resource.id={ResourceId}",
        $"vpole.resource_deployment.id={ResourceDeploymentId}");
}
