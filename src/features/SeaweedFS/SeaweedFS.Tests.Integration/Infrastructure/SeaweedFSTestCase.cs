// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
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
    public const string Route = "/api/v1/seaweedfs/";

    public static readonly System.Text.Json.JsonSerializerOptions Json = PoleHttpJson.CreateSerializerOptions();

    public SeaweedFSTestHost Host { get; } = host;
    public string TenantId { get; } = tenantId;
    public string UserId { get; } = userId;
    public TestResourceGroup Group { get; } = group;
    public SeaweedFSTenantFakes Fakes { get; } = host.Fakes.Add(tenantId);

    public IMongoCollection<SeaweedFSService> Instances => Collection<SeaweedFSService>("SeaweedFS");
    public IMongoCollection<SeaweedFSBucket> Buckets => Collection<SeaweedFSBucket>("SeaweedFSBuckets");

    public IMongoCollection<T> Collection<T>(string name) => Host.Database.GetCollection<T>(name);

    public HttpClient CreateClient()
    {
        var client = Host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, UserId);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", TenantId);
        return client;
    }

    public CreateSeaweedFSServiceRequestBody CreateBody(string name = "seaweedfs-main") =>
        SeaweedFSTestData.CreateBody(Group.Id, name);

    public async Task<CreateSeaweedFSServiceResponse> CreateInstanceAsync(
        HttpClient client,
        CreateSeaweedFSServiceRequestBody? body = null)
    {
        using var created = await client.PostAsJsonAsync(Route, body ?? CreateBody(), Json);
        return await ReadAsync<CreateSeaweedFSServiceResponse>(created, HttpStatusCode.Accepted);
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    public void Dispose() => Host.Fakes.Remove(TenantId);
}
