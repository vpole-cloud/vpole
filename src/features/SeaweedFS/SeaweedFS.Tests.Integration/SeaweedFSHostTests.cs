// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Outbox.Domain;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSHostTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    [Fact]
    public async Task Tenant_header_is_required_and_downstream_secret_rejection_rolls_back_create()
    {
        Case.Fakes.CreateSecret = (
            _, _,
            _) => Task.FromResult<ManagedSecretMutationOutcome>(new ManagedSecretReferenceRejected());
        using var client = Case.Host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, Case.UserId);
        var body = Case.CreateBody();
        using var missing = await client.PostAsJsonAsync(Route, body, Json);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", Case.TenantId);
        using var rejected = await client.PostAsJsonAsync(Route, body, Json);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.All(await CountOwnedDocumentsAsync(), owned => Assert.Equal(0, owned.Count));

        // The same counts prove that an accepted create writes each of these documents for this tenant.
        Case.Fakes.CreateSecret = null;
        await Case.CreateInstanceAsync(client, body);
        Assert.All(
            await CountOwnedDocumentsAsync(),
            owned => Assert.True(owned.Count > 0, owned.Collection + " has no document for the tenant."));
    }

    private async Task<IReadOnlyList<(string Collection, long Count)>> CountOwnedDocumentsAsync()
    {
        // Typed filters follow each owner's stored TenantId representation; a raw string filter can match nothing.
        var counts = new List<(string, long)>
        {
            ("SeaweedFS", await Case.Instances.CountDocumentsAsync(item => item.TenantId == Case.TenantId)),
            ("ResourceDeployments",
                await Case.Collection<ResourceDeployment>("ResourceDeployments")
                    .CountDocumentsAsync(item => item.TenantId == Case.TenantId)),
            ("ResourceRegistrations",
                await Case.Collection<ResourceRegistration>("ResourceRegistrations")
                    .CountDocumentsAsync(item => item.TenantId == Case.TenantId)),
            ("OutboxMessages",
                await Case.Collection<OutboxMessage>("OutboxMessages")
                    .CountDocumentsAsync(message => message.TenantId == Case.TenantId &&
                        message.EventType == "pole.seaweedfs/v1/seaweedfs-service-created")),
        };
        var owned = Builders<BsonDocument>.Filter.Eq("TenantId", Case.TenantId);
        foreach (var name in new[] { "Secrets", "SecretVersions" })
            counts.Add((name, await Case.Collection<BsonDocument>(name).CountDocumentsAsync(owned)));
        return counts;
    }

    [Fact]
    public async Task Prepared_instance_without_a_source_can_be_deleted_but_not_restored()
    {
        using var client = Case.CreateClient();
        using var created = await client.PostAsJsonAsync(Route, Case.CreateBody(), Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var serviceId = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!.SeaweedFSId;
        var services = Case.Instances;
        var stored = await services.Find(x => x.Id == serviceId).SingleAsync();
        // A source can be detached while its instance is still prepared.
        await services.ReplaceOneAsync(
            x => x.Id == serviceId,
            stored with { Lifecycle = new PreparedSeaweedFSLifecycle() });
        var deployments = Case.Collection<ResourceDeployment>("ResourceDeployments");
        var placementRevision = (await deployments.Find(x => x.ResourceId == serviceId).SingleAsync()).Revision;

        using var deleted = await client.DeleteAsync(Route + serviceId + "?expectedRevision=" + stored.Revision);

        Assert.True(deleted.StatusCode == HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>(
            (await services.Find(x => x.Id == serviceId).SingleAsync()).Lifecycle);
        Assert.Equal(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc);
        Assert.Equal(placementRevision, (await deployments.Find(x => x.ResourceId == serviceId).SingleAsync()).Revision);
        using var restore = await client.PostAsJsonAsync(
            Route + serviceId + "/restore",
            new { expectedRevision = stored.Revision + 1 },
            Json);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);
    }

    [Fact]
    public async Task Admin_credentials_require_current_admin_membership_and_reveals_are_audited_without_values()
    {
        using var client = Case.CreateClient();
        using var created = await client.PostAsJsonAsync(Route, Case.CreateBody(), Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var service = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!;
        var credentialsRoute = Route + service.SeaweedFSId + "/credentials";
        using var revealed = await client.GetAsync(credentialsRoute);
        Assert.True(revealed.StatusCode == HttpStatusCode.OK, await revealed.Content.ReadAsStringAsync());
        Assert.True(revealed.Headers.CacheControl?.NoStore);
        var credentials = (await revealed.Content.ReadFromJsonAsync<SeaweedFSCredentialsDto>(Json))!;
        Assert.False(string.IsNullOrWhiteSpace(credentials.AccessKey));
        var audits = await Case.Collection<OutboxMessage>("OutboxMessages")
            .Find(x => x.TenantId == Case.TenantId && x.EventType == "pole.seaweedfs/v1/credentials-revealed")
            .ToListAsync();
        var audit = Assert.Single(audits);
        var tenants = Case.Collection<Tenant>("Tenants");
        var tenant = await tenants.Find(x => x.Id == Case.TenantId).SingleAsync();
        Assert.Contains(Case.UserId, audit.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(credentials.AccessKey, audit.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(credentials.SecretKey, audit.PayloadJson, StringComparison.Ordinal);
        await tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = tenant.Members.Select(member => member with { Role = TenantRole.Admin }).ToImmutableList()
            });
        using var revealedByAdmin = await client.GetAsync(credentialsRoute);
        Assert.True(
            revealedByAdmin.StatusCode == HttpStatusCode.OK,
            await revealedByAdmin.Content.ReadAsStringAsync());
        await tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = tenant.Members.Select(member => member with { Role = TenantRole.Member }).ToImmutableList()
            });
        using var deniedMember = await client.GetAsync(credentialsRoute);
        Assert.Equal(HttpStatusCode.Forbidden, deniedMember.StatusCode);
        using var bucketCreated = await client.PostAsJsonAsync(
            Route + service.SeaweedFSId + "/buckets",
            new { name = "assets" },
            Json);
        Assert.True(bucketCreated.StatusCode == HttpStatusCode.OK, await bucketCreated.Content.ReadAsStringAsync());
        var bucket = (await bucketCreated.Content.ReadFromJsonAsync<SeaweedFSBucketDto>(Json))!;
        using var bucketCredentials
            = await client.GetAsync(Route + service.SeaweedFSId + "/buckets/" + bucket.Id + "/credentials");
        Assert.True(
            bucketCredentials.StatusCode == HttpStatusCode.OK,
            await bucketCredentials.Content.ReadAsStringAsync());
    }
}
