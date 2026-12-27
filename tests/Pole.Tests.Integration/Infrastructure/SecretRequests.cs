// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using Pole.ASP.Helpers;

namespace Pole.Tests.Integration.Infrastructure;

internal static class SecretRequests
{
    /// <summary>Supplies values as the console does: it reads the Secret and replaces the version that it read.</summary>
    public static async Task<HttpResponseMessage> SupplySecretValuesAsync(
        this HttpClient client,
        string secretId,
        params (string Key, string Value)[] values)
    {
        using var read = await client.GetAsync($"/api/v1/secrets/{secretId}");
        read.EnsureSuccessStatusCode();
        using var secret = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        return await client.SupplySecretValuesAsync(
            secret.RootElement.GetProperty("name").GetString()!,
            read.Headers.ETag!.ToString(),
            values);
    }

    public static async Task<HttpResponseMessage> SupplySecretValuesAsync(
        this HttpClient client,
        string name,
        string? ifMatch,
        (string Key, string Value)[] values)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/secrets/{name}/values");
        request.Content = JsonContent.Create(
            new { values = values.ToDictionary(item => item.Key, item => item.Value) });
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation(ResourceETag.IfMatch, ifMatch);
        return await client.SendAsync(request);
    }
}
