// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Domain;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;
using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;

/// <summary>One case's tenant, owner, resource group and fakes on a shared host.</summary>
public sealed class SeaweedFSTestCase(
    SeaweedFSTestHost host,
    string tenantId,
    string userId,
    TestResourceGroup group
) : IDisposable
{
    private readonly IServiceScope _scope = host.Services.CreateScope();

    public const string Route = "/api/v1/seaweedfs/";

    public static readonly System.Text.Json.JsonSerializerOptions Json = PoleHttpJson.CreateSerializerOptions();

    public SeaweedFSTestHost Host { get; } = host;
    public string TenantId { get; } = tenantId;
    public string UserId { get; } = userId;

    /// <summary>The signed-in user, with the email the test authentication issues.</summary>
    public CurrentUser User => new(UserId, TestPlatformDefaults.UserEmail);

    public TestResourceGroup Group { get; } = group;
    public SeaweedFSTenantFakes Fakes { get; } = host.Fakes.Add(tenantId);

    public IMongoCollection<SeaweedFSService> Instances => Collection<SeaweedFSService>("SeaweedFS");
    public IMongoCollection<SeaweedFSBucket> Buckets => Collection<SeaweedFSBucket>("SeaweedFSBuckets");

    public IMongoCollection<T> Collection<T>(string name) => Host.Database.GetCollection<T>(name);

    public T Service<T>()
        where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    /// <summary>Composes a handler or workflow from the host, replacing only the supplied dependencies.</summary>
    public T Create<T>(params object[] replacements) =>
        ActivatorUtilities.CreateInstance<T>(_scope.ServiceProvider, replacements);

    public HttpClient CreateClient()
    {
        var client = Host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, UserId);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", TenantId);
        return client;
    }

    public CreateSeaweedFSServiceRequestBody CreateBody(string name = "seaweedfs-main") =>
        SeaweedFSTestData.CreateBody(Group.Name, name);

    public async Task<CreateSeaweedFSServiceResponse> CreateInstanceAsync(
        HttpClient client,
        CreateSeaweedFSServiceRequestBody? body = null)
    {
        using var created = await client.PostAsJsonAsync(Route, body ?? CreateBody(), Json);
        return await ReadAsync<CreateSeaweedFSServiceResponse>(created, HttpStatusCode.Accepted);
    }

    /// <summary>Changes an instance by its name, with the version that the client read, if any.</summary>
    public static async Task<HttpResponseMessage> ChangeAsync(
        HttpClient client,
        string name,
        object body,
        string? ifMatch = null) => await SendAsync(
        client,
        HttpMethod.Put,
        name,
        ifMatch,
        JsonContent.Create(body, options: Json));

    public static Task<HttpResponseMessage> RestoreAsync(
        HttpClient client,
        string name,
        string? ifMatch = null) => SendAsync(client, HttpMethod.Post, name + "/restore", ifMatch);

    public static Task<HttpResponseMessage> EraseAsync(
        HttpClient client,
        string name,
        string? ifMatch = null) => SendAsync(client, HttpMethod.Post, name + "/erase", ifMatch);

    /// <summary>Deletes an instance by its name. An instance of this host has no connections to confirm.</summary>
    public static Task<HttpResponseMessage> DeleteAsync(
        HttpClient client,
        string name,
        string? ifMatch = null) => SendAsync(client, HttpMethod.Delete, name, ifMatch);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string? ifMatch,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, Route + path);
        request.Content = content;
        if (ifMatch is not null)
            Assert.True(request.Headers.TryAddWithoutValidation("If-Match", ifMatch));
        return await client.SendAsync(request);
    }

    /// <summary>Creates an active instance as the case's user.</summary>
    public async Task<SeaweedFSService> SeedInstanceAsync(string name = "seaweedfs-main")
    {
        using var client = CreateClient();
        return await LoadInstanceAsync((await CreateInstanceAsync(client, CreateBody(name))).SeaweedFSId);
    }

    public async Task<SeaweedFSBucket> SeedBucketAsync(string instanceId, string name = "assets")
    {
        var outcome = await Create<CreateSeaweedFSBucketHandler>()
            .HandleAsync(new CreateSeaweedFSBucketRequest(instanceId, new(name), TenantId, User));
        return await LoadBucketAsync(Assert.IsType<SeaweedFSBucketDto>(outcome.Value).Id);
    }

    public Task<SeaweedFSService> LoadInstanceAsync(string id) => Instances.Find(item => item.Id == id).SingleAsync();
    public Task<SeaweedFSBucket> LoadBucketAsync(string id) => Buckets.Find(item => item.Id == id).SingleAsync();

    public async Task SetRoleAsync(TenantRole role)
    {
        var tenants = Collection<Tenant>("Tenants");
        var tenant = await tenants.Find(item => item.Id == TenantId).SingleAsync();
        await tenants.ReplaceOneAsync(
            item => item.Id == TenantId,
            tenant with { Members = tenant.Members.Select(member => member with { Role = role }).ToImmutableList() });
    }

    public Task<long> CountEventsAsync(string eventType) => Collection<OutboxMessage>("OutboxMessages")
        .CountDocumentsAsync(message => message.TenantId == TenantId && message.EventType == eventType);

    /// <summary>Change events after the creations; a creation sends one of each itself.</summary>
    public async Task<long> CountChangesAsync() =>
        await CountEventsAsync("pole.seaweedfs/v1/seaweedfs-service-changed") -
        await CountEventsAsync("pole.seaweedfs/v1/seaweedfs-service-created");

    /// <summary>This tenant's audit records, oldest first.</summary>
    public Task<List<TenantAuditRecord>> AuditRecordsAsync() => Collection<TenantAuditRecord>("TenantAuditRecords")
        .Find(record => record.TenantId == TenantId)
        .SortBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id)
        .ToListAsync();

    public Task<long> CountAuditRecordsAsync(string actionId) => Collection<TenantAuditRecord>("TenantAuditRecords")
        .CountDocumentsAsync(record => record.TenantId == TenantId && record.ActionId == actionId);

    /// <summary>Counts every document an accepted create writes for this tenant.</summary>
    public async Task<IReadOnlyList<(string Collection, long Count)>> CountCreatedDocumentsAsync()
    {
        // Typed filters follow each owner's stored TenantId representation; a raw string filter can match nothing.
        var counts = new List<(string, long)>
        {
            ("SeaweedFS", await Instances.CountDocumentsAsync(item => item.TenantId == TenantId)),
            ("ResourceDeployments",
                await Collection<ResourceDeployment>("ResourceDeployments")
                    .CountDocumentsAsync(item => item.TenantId == TenantId)),
            ("ResourceRegistrations",
                await Collection<ResourceRegistration>("ResourceRegistrations")
                    .CountDocumentsAsync(item => item.TenantId == TenantId)),
            ("OutboxMessages", await CountEventsAsync("pole.seaweedfs/v1/seaweedfs-service-created")),
        };
        var owned = Builders<BsonDocument>.Filter.Eq("TenantId", TenantId);
        foreach (var name in new[] { "Secrets", "SecretVersions" })
            counts.Add((name, await Collection<BsonDocument>(name).CountDocumentsAsync(owned)));
        return counts;
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    public void Dispose()
    {
        _scope.Dispose();
        Host.Fakes.Remove(TenantId);
    }
}
