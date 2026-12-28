// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Destinations;
using Pole.Features.Backups.Application.Endpoints.Policies;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

/// <summary>Writes by name, as the console sends them: a change has the version that the reader saw.</summary>
internal static class BackupRequests
{
    private const string Route = "/api/v1/backups";

    public static string ETagOf(string id, long revision) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{id}.{revision}\"");

    /// <summary>The request that stores this configuration in the group and with the Secret of the test setup.</summary>
    public static CreateBackupDestinationBody Creation(this BackupDestinationInput input) => new(
        input.Name,
        BackupTestSetup.Group,
        input.Endpoint,
        input.Bucket,
        input.Prefix,
        new(BackupTestSetup.Secret, input.AccessKeyIdKey, input.SecretAccessKeyKey));

    /// <summary>A daily policy for a source of <see cref="BackupTestSetup.SeedSourceAsync" />.</summary>
    public static CreateBackupPolicyBody Policy(string sourceId, string destination) => new(
        "daily",
        new(TestBackupSource.Kind, TestBackupSource.NameOf(sourceId)),
        destination,
        "0 2 * * *",
        30);

    public static Task<HttpResponseMessage>
        PostDestinationAsync(this HttpClient client, BackupDestinationInput input) =>
        client.PostAsJsonAsync($"{Route}/destinations", input.Creation());

    public static Task<HttpResponseMessage> PostPolicyAsync(this HttpClient client, CreateBackupPolicyBody policy) =>
        client.PostAsJsonAsync($"{Route}/policies", policy);

    public static async Task<BackupDestinationDto> ConnectAsync(this HttpClient client, BackupDestinationInput input)
    {
        using var created = await client.PostDestinationAsync(input);
        return await client.CreatedAsync<BackupDestinationDto>(created);
    }

    public static async Task<BackupPolicyDto> BackUpAsync(
        this HttpClient client,
        string sourceId,
        BackupDestinationDto destination)
    {
        using var created = await client.PostPolicyAsync(Policy(sourceId, destination.Name));
        return await client.CreatedAsync<BackupPolicyDto>(created);
    }

    private static async Task<T> CreatedAsync<T>(this HttpClient client, HttpResponseMessage created)
    {
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await client.GetFromJsonAsync<T>(created.Headers.Location))!;
    }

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
