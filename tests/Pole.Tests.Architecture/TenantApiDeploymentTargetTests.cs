// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     An installation has one cluster, and only its platform API names it. The test reads the committed OpenAPI
///     document, which CI compares with the server.
/// </summary>
public sealed class TenantApiDeploymentTargetTests
{
    private const string Snapshot = "src/api/frontend/ui-tests/openapi.json";

    /// <summary>
    ///     Fields with "target" in the name that do not mean a cluster. <c>targets</c> are the places where a connection is
    ///     applied, listed without an identity.
    /// </summary>
    private static readonly string[] OtherMeanings =
    [
        "AdoptionBindingView.targetScope", "AutoscalingMetricDto.targetAverageUtilization",
        "BackupOperationDto.targetTime",
        "FunctionScalingPolicy.targetConcurrencyPerInstance", "PortMappingDto.targetPort",
        "ResourceConnectionDto.targets",
        "RestoreBackupBody.targetTime", "RollbackWebServiceRequestBody.targetRevision",
    ];

    [Fact]
    public void Tenant_requests_and_responses_do_not_name_a_deployment_target()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(ArchitectureSources.RepositoryRoot, Snapshot)));
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var tenantPaths = document.RootElement
            .GetProperty("paths")
            .EnumerateObject()
            .Where(path => !path.Name.StartsWith("/api/v1/platform/", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(tenantPaths);

        Assert.DoesNotContain(tenantPaths, path => NamesATarget(path.Name));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in tenantPaths)
            Collect(path.Value, path.Name, schemas, visited, names);

        // An unused entry leaves the list, so it cannot hide a later field.
        Assert.Equal(OtherMeanings.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    private static void Collect(
        JsonElement element,
        string owner,
        JsonElement schemas,
        HashSet<string> visited,
        HashSet<string> names)
    {
        if (element.ValueKind is JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                Collect(item, owner, schemas, visited, names);
            return;
        }

        if (element.ValueKind is not JsonValueKind.Object)
            return;

        if (element.TryGetProperty("$ref", out var reference) && reference.ValueKind is JsonValueKind.String)
        {
            var schema = reference.GetString()!.Split('/')[^1];
            if (visited.Add(schema))
                Collect(schemas.GetProperty(schema), schema, schemas, visited, names);
            return;
        }

        // A parameter is an object with a name and a place; a schema lists its fields in "properties".
        if (element.TryGetProperty("in", out _) && element.TryGetProperty("name", out var parameter) &&
            parameter.ValueKind is JsonValueKind.String && NamesATarget(parameter.GetString()!))
            names.Add($"{owner}.{parameter.GetString()}");
        if (element.TryGetProperty("properties", out var properties) && properties.ValueKind is JsonValueKind.Object)
            names.UnionWith(
                properties.EnumerateObject()
                    .Where(property => NamesATarget(property.Name))
                    .Select(property => $"{owner}.{property.Name}"));
        foreach (var property in element.EnumerateObject())
            Collect(property.Value, owner, schemas, visited, names);
    }

    private static bool NamesATarget(string name) => name.Contains("target", StringComparison.OrdinalIgnoreCase);
}
