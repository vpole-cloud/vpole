// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SeaweedFS.Application;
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
        Assert.All(await Case.CountCreatedDocumentsAsync(), owned => Assert.Equal(0, owned.Count));

        // The same counts prove that an accepted create writes each of these documents for this tenant.
        Case.Fakes.CreateSecret = null;
        await Case.CreateInstanceAsync(client, body);
        Assert.All(
            await Case.CountCreatedDocumentsAsync(),
            owned => Assert.True(owned.Count > 0, owned.Collection + " has no document for the tenant."));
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

        using var deleted = await SeaweedFSTestCase.DeleteAsync(client, stored.Name);

        Assert.True(deleted.StatusCode == HttpStatusCode.Accepted, await deleted.Content.ReadAsStringAsync());
        var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>(
            (await services.Find(x => x.Id == serviceId).SingleAsync()).Lifecycle);
        Assert.Equal(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc);
        Assert.Equal(
            placementRevision,
            (await deployments.Find(x => x.ResourceId == serviceId).SingleAsync()).Revision);
        using var restore = await SeaweedFSTestCase.RestoreAsync(client, stored.Name);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);
    }

    [Fact]
    public async Task Credentials_require_current_admin_membership_and_reveals_are_audited_without_values()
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
        var audit = Assert.Single(
            await Case.AuditRecordsAsync(),
            record => record.ActionId == "pole/seaweedfs.credentials-read");
        Assert.Equal(AuditRecordVisibility.Administrators, audit.Visibility);
        Assert.Equal(new UserAuditActorRecord(Case.User.UserId, Case.User.Email), audit.Actor);
        var stored = audit.ToBsonDocument().ToJson();
        Assert.DoesNotContain(credentials.AccessKey, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(credentials.SecretKey, stored, StringComparison.Ordinal);
        var tenants = Case.Collection<Tenant>("Tenants");
        var tenant = await tenants.Find(x => x.Id == Case.TenantId).SingleAsync();
        await tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = tenant.Members.Select(member => member with { Role = TenantRole.Admin }).ToImmutableList()
            });
        using var revealedByAdmin = await client.GetAsync(credentialsRoute);
        Assert.True(revealedByAdmin.StatusCode == HttpStatusCode.OK, await revealedByAdmin.Content.ReadAsStringAsync());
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
        var bucketCredentialsRoute = Route + service.SeaweedFSId + "/buckets/" + bucket.Id + "/credentials";
        using var deniedBucketMember = await client.GetAsync(bucketCredentialsRoute);
        Assert.Equal(HttpStatusCode.Forbidden, deniedBucketMember.StatusCode);
        Assert.Contains(
            SeaweedFSPermissions.CredentialsRead,
            await deniedBucketMember.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await Case.SetRoleAsync(TenantRole.Admin);
        using var bucketCredentials = await client.GetAsync(bucketCredentialsRoute);
        Assert.True(
            bucketCredentials.StatusCode == HttpStatusCode.OK,
            await bucketCredentials.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Instance_and_bucket_lifecycle_binds_and_persists_through_the_real_pipeline()
    {
        using var client = Case.CreateClient();
        using var capacity = await client.GetAsync(
            Route + "capacity?mode=Replicated&sizeGb=10&usesExistingPostgres=true");
        Assert.Equal(
            new GetSeaweedFSCapacityOutcome(33, 12),
            await SeaweedFSTestCase.ReadAsync<GetSeaweedFSCapacityOutcome>(capacity, HttpStatusCode.OK));

        var instance = Route + (await Case.CreateInstanceAsync(client)).SeaweedFSId;
        using var tagged = await SeaweedFSTestCase.ChangeAsync(
            client,
            "seaweedfs-main",
            new { tags = new[] { "blue" } });
        Assert.Equal(HttpStatusCode.Accepted, tagged.StatusCode);

        using var createdBucket = await client.PostAsJsonAsync(instance + "/buckets", new { name = "assets" }, Json);
        var bucket = await SeaweedFSTestCase.ReadAsync<SeaweedFSBucketDto>(createdBucket, HttpStatusCode.OK);
        var bucketRoute = instance + "/buckets/" + bucket.Id;
        using var deletedBucket = await client.DeleteAsync(bucketRoute + "?expectedRevision=1");
        Assert.Equal(HttpStatusCode.OK, deletedBucket.StatusCode);
        using var restoredBucket = await client.PostAsJsonAsync(
            bucketRoute + "/restore",
            new { expectedRevision = 2 },
            Json);
        Assert.Equal(HttpStatusCode.OK, restoredBucket.StatusCode);
        using var buckets = await client.GetAsync(instance + "/buckets");
        var listed = Assert.Single(await SeaweedFSTestCase.ReadAsync<SeaweedFSBucketDto[]>(buckets, HttpStatusCode.OK));
        Assert.Equal((bucket.Id, 3L, SeaweedFSLifecycleState.Active), (listed.Id, listed.Revision, listed.Lifecycle));

        // Tags and three bucket changes each advanced the instance revision.
        var usage = await ComputeUsageAsync(instance[Route.Length..]);
        using var deleted = await SeaweedFSTestCase.DeleteAsync(client, "seaweedfs-main");
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        using var closed = await client.GetAsync(instance);
        var deleting = await ReadInstanceAsync(closed);
        Assert.Equal((SeaweedFSLifecycleState.Deleting, 7L), (deleting.Lifecycle, deleting.Revision));
        // It is kept for a while and still uses its compute profile.
        Assert.Equal(
            usage with { DeletedResources = usage.DeletedResources + 1 },
            await ComputeUsageAsync(deleting.Id));
        using var restored = await SeaweedFSTestCase.RestoreAsync(client, "seaweedfs-main");
        Assert.Equal(HttpStatusCode.Accepted, restored.StatusCode);
        using var read = await client.GetAsync(instance);
        var current = await ReadInstanceAsync(read);
        Assert.Equal((SeaweedFSLifecycleState.Active, 8L), (current.Lifecycle, current.Revision));
        Assert.Equal(usage, await ComputeUsageAsync(deleting.Id));
        Assert.Equal(["blue"], current.Tags);
        using var list = await client.GetAsync(Route + "?search=seaweed&pageSize=5");
        Assert.Single((await SeaweedFSTestCase.ReadAsync<ListSeaweedFSOutcome>(list, HttpStatusCode.OK)).Items);
        using var invalid = await client.GetAsync(Route + "?pageSize=101");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Theory]
    [InlineData("GET", "", true)]
    [InlineData("GET", "capacity?mode=SingleNode&sizeGb=1", true)]
    [InlineData("GET", "{id}", true)]
    [InlineData("GET", "{id}/buckets", true)]
    [InlineData("POST", "", false)]
    [InlineData("PUT", "{name}", false)]
    [InlineData("GET", "{name}/deletion", false)]
    [InlineData("DELETE", "{name}", false)]
    [InlineData("POST", "{name}/restore", false)]
    [InlineData("POST", "{name}/erase", false)]
    [InlineData("GET", "{id}/credentials", false)]
    [InlineData("POST", "{id}/buckets", false)]
    [InlineData("DELETE", "{id}/buckets/{bucket}?expectedRevision=1", false)]
    [InlineData("POST", "{id}/buckets/{bucket}/restore", false)]
    [InlineData("POST", "{id}/buckets/{bucket}/erase", false)]
    [InlineData("POST", "{id}/buckets/{bucket}/rotate-credentials", false)]
    [InlineData("GET", "{id}/buckets/{bucket}/credentials", false)]
    public async Task Viewers_only_read_and_outsiders_are_rejected_by_every_endpoint(
        string method,
        string path,
        bool viewerAllowed)
    {
        var instance = await Case.SeedInstanceAsync();
        var bucket = await Case.SeedBucketAsync(instance.Id);
        var recorded = (await Case.AuditRecordsAsync()).Count;
        await Case.SetRoleAsync(TenantRole.Viewer);
        var target = Route + path.Replace("{id}", instance.Id, StringComparison.Ordinal)
            .Replace("{name}", instance.Name, StringComparison.Ordinal)
            .Replace("{bucket}", bucket.Id, StringComparison.Ordinal);

        using var viewer = Case.CreateClient();
        using var viewed = await viewer.SendAsync(Request(method, target));
        Assert.True(
            viewed.StatusCode == (viewerAllowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden),
            await viewed.Content.ReadAsStringAsync());

        using var outsider = Case.Host.GetClient();
        outsider.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, "outsider-" + Case.TenantId);
        outsider.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", Case.TenantId);
        using var rejected = await outsider.SendAsync(Request(method, target));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);

        using var anonymous = Case.Host.GetClient();
        anonymous.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", Case.TenantId);
        using var unauthenticated = await anonymous.SendAsync(Request(method, target));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        Assert.Equal(3, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(bucket, await Case.LoadBucketAsync(bucket.Id));
        Assert.Equal(recorded, (await Case.AuditRecordsAsync()).Count);
    }

    private HttpRequestMessage Request(string method, string target)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), target);
        // Valid bodies keep request validation from hiding an authorization result.
        request.Content = method switch
        {
            "PUT" => JsonContent.Create(new { tags = new[] { "blue" } }, options: Json),
            "POST" when target == Route => JsonContent.Create(Case.CreateBody("denied"), options: Json),
            "POST" when target.EndsWith("/buckets", StringComparison.Ordinal) => JsonContent.Create(
                new { name = "denied" },
                options: Json),
            "POST" => JsonContent.Create(new { expectedRevision = 1 }, options: Json),
            _ => null
        };
        return request;
    }

    private async Task<ComputeProfileUsage> ComputeUsageAsync(string serviceId)
    {
        var deployment = await Case.Collection<ResourceDeployment>("ResourceDeployments")
            .Find(item => item.ResourceId == serviceId)
            .FirstAsync();
        return await Case.Service<CountComputeProfileUsage>()(
            deployment.ResolvedPlacement.Compute.ComputeProfileId);
    }

    private static Task<SeaweedFSServiceDto> ReadInstanceAsync(HttpResponseMessage response) =>
        SeaweedFSTestCase.ReadAsync<SeaweedFSServiceDto>(response, HttpStatusCode.OK);
}
