// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net.Http.Json;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Policies;

namespace Pole.Features.Backups.Tests.Integration;

/// <summary>Changes by name, as the console sends them: with the version that the reader saw.</summary>
internal static class BackupRequests
{
    private const string Route = "/api/v1/backups";

    public static string ETagOf(string id, long revision) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{id}.{revision}\"");

    public static UpdateBackupPolicyBody Update(this BackupPolicyDto policy, string destination) => new(
        destination,
        policy.Schedule,
        policy.RetentionDays,
        policy.Suspended);

    public static Task<HttpResponseMessage> PutPolicyAsync(
        this HttpClient client,
        BackupPolicyDto read,
        UpdateBackupPolicyBody body) => client.SendVersionAsync(
        HttpMethod.Put,
        $"policies/{read.Name}",
        ETagOf(read.Id, read.Revision),
        body);

    public static Task<HttpResponseMessage> DeletePolicyAsync(this HttpClient client, BackupPolicyDto read) =>
        client.SendVersionAsync(HttpMethod.Delete, $"policies/{read.Name}", ETagOf(read.Id, read.Revision));

    public static Task<HttpResponseMessage> DeleteDestinationAsync(this HttpClient client, BackupDestinationDto read) =>
        client.SendVersionAsync(HttpMethod.Delete, $"destinations/{read.Name}", ETagOf(read.Id, read.Revision));

    public static async Task<BackupPolicyDto> PolicyAsync(this HttpClient client, string id) =>
        (await client.GetFromJsonAsync<BackupPolicyDto>($"{Route}/policies/{id}"))!;

    public static async Task<HttpResponseMessage> SendVersionAsync(
        this HttpClient client,
        HttpMethod method,
        string path,
        string? ifMatch,
        object? body = null)
    {
        using var request = new HttpRequestMessage(method, $"{Route}/{path}");
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation(ResourceETag.IfMatch, ifMatch);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType());
        return await client.SendAsync(request);
    }
}
