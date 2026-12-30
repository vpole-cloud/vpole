// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

public sealed partial class PoleE2EFixture
{
    /// <summary>
    ///     Requests the deletion of a service together with the connections that it has now. A service that is gone or is
    ///     already being deleted is left alone, so that a cleanup can call this at any moment.
    /// </summary>
    public Task RequestWebServiceDeletionAsync(
        string id,
        TestUser user,
        string? tenantId,
        CancellationToken ct) => TestWait.UntilAsync(
        async probe =>
        {
            if (await ReadIfPresentAsync($"/api/v1/web-services/{id}") is not { } service ||
                service.GetProperty("lifecycle").GetString() == "Deleting")
                return true;

            var path = $"/api/v1/web-services/{service.GetProperty("name").GetString()}";
            if (await ReadIfPresentAsync($"{path}/deletion") is not { } connections)
                return false;

            var confirmed = connections.GetProperty("confirmation").GetString();
            using var request = CreateAuthenticatedRequest(
                HttpMethod.Delete,
                confirmed is null ? path : $"{path}?confirmedConnections={Uri.EscapeDataString(confirmed)}",
                user,
                tenantId);
            // Another service can have the name by now.
            request.Headers.TryAddWithoutValidation("If-Match", VersionOf(service));
            using var response = await Api.SendAsync(request, probe);
            // The service or its connections changed after the reads, or a build still runs.
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed
                or HttpStatusCode.NotFound)
                return false;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"The deletion of a web service returned HTTP {(int)response.StatusCode} " +
                    $"({await ApiProblemCode.ReadAsync(response, probe)}).",
                    null,
                    response.StatusCode);
            return true;

            async Task<JsonElement?> ReadIfPresentAsync(string address)
            {
                using var read = CreateAuthenticatedRequest(HttpMethod.Get, address, user, tenantId);
                using var answer = await Api.SendAsync(read, probe);
                if (answer.StatusCode == HttpStatusCode.NotFound)
                    return null;
                answer.EnsureSuccessStatusCode();
                return await answer.Content.ReadFromJsonAsync<JsonElement>(probe);
            }
        },
        TimeSpan.FromMinutes(2),
        "The deletion of a web service was not accepted.",
        ct,
        pollInterval: TimeSpan.FromSeconds(1));

    /// <summary>The name of an Alpha group, for a test that keeps only its ID.</summary>
    public async Task<string> ReadResourceGroupNameAsync(string resourceGroupId, CancellationToken ct)
    {
        using var request = CreateAuthenticatedRequest(
            HttpMethod.Get,
            $"/api/v1/resource-groups/{resourceGroupId}",
            Alpha,
            Alpha.DefaultTenantId);
        using var response = await Api.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("name").GetString()!;
    }

    /// <summary>The version that a read returned, as a write names it.</summary>
    public static string VersionOf(JsonElement service) =>
        $"\"{service.GetProperty("id").GetString()}.{service.GetProperty("configurationRevision").GetInt64()}\"";

    /// <summary>The specification of a read as a write takes it: with names instead of IDs.</summary>
    public static JsonObject WebServiceSpecToWrite(JsonElement service)
    {
        var spec = JsonSerializer.Deserialize<JsonObject>(service.GetProperty("spec").GetRawText())!;
        if (spec["imageAuthority"]?["mode"]?.GetValue<string>() is { } mode and not "Direct")
            spec["image"] = null;
        spec.Remove("imageAuthority");
        foreach (var (references, id) in new[]
                 {
                     ("connectionEnvironmentReferences", "connectionId"), ("secretEnvironmentReferences", "secretId"),
                 })
        foreach (var (_, reference) in spec["config"]![references]!.AsObject())
            reference!.AsObject().Remove(id);
        return spec;
    }
}
