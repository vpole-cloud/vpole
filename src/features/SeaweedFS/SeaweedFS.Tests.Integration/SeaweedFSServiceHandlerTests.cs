// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.Tenants.Domain;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>Real Mongo-backed instance handlers; only the dependency under failure is replaced.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSServiceHandlerTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const string CredentialsRead = "pole/seaweedfs.credentials-read";

    private static string Id() => ObjectId.GenerateNewId().ToString();

    // Create

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, 1)]
    [InlineData(SeaweedFSMode.Replicated, 3)]
    public async Task Create_persists_the_topology_and_its_fixed_replicas(SeaweedFSMode mode, int replicas)
    {
        using var client = Case.CreateClient();

        var response = await Case.CreateInstanceAsync(client, Case.CreateBody() with { Mode = mode });

        var instance = await Case.LoadInstanceAsync(response.SeaweedFSId);
        Assert.Equal(mode, instance.Spec.Mode);
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(Case.Group.DefaultIsolationScopeId, response.Placement.IsolationScopeId);
        Assert.Equal(replicas, response.Placement.FixedReplicas);
        Assert.All(await Case.CountCreatedDocumentsAsync(), item => Assert.True(item.Count > 0, item.Collection));
    }

    [Fact]
    public async Task Create_rejects_a_duplicate_name_in_the_tenant_without_extra_state()
    {
        await Case.SeedInstanceAsync();
        var before = await Case.CountCreatedDocumentsAsync();

        await AssertCreateRefusedAsync(Case.CreateBody(), HttpStatusCode.Conflict, "seaweedfs.name-conflict");

        Assert.Equal(before, await Case.CountCreatedDocumentsAsync());
    }

    [Fact]
    public async Task Create_names_the_field_of_an_unknown_reference()
    {
        var body = Case.CreateBody();
        foreach (var (field, changed) in new[]
                 {
                     ("placement.deploymentTarget", body with { Placement = new(DeploymentTarget: "missing") }),
                     ("placement.computeProfile", body with { Placement = new(ComputeProfile: "missing") }),
                     ("placement.isolationScope", body with { Placement = new(IsolationScope: "missing") }),
                     ("storage.profile", body with { Storage = body.Storage with { Profile = "missing" } }),
                 })
        {
            var problem = await AssertCreateRefusedAsync(
                changed,
                HttpStatusCode.UnprocessableEntity,
                "seaweedfs.reference-unavailable");
            Assert.Equal(
                (field, "missing"),
                (problem.GetProperty("field").GetString(), problem.GetProperty("name").GetString()));
        }

        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rejects_an_unknown_group()
    {
        await AssertCreateRefusedAsync(
            Case.CreateBody() with { ResourceGroup = "missing" },
            HttpStatusCode.NotFound,
            "resource-groups.not-found");
        await AssertNothingCreatedAsync();
    }

    /// <summary>The mode is fixed after creation, so a body that keeps it in the former <c>spec</c> is refused.</summary>
    [Fact]
    public async Task Create_rejects_a_body_without_a_mode_or_with_the_former_IDs()
    {
        using var client = Case.CreateClient();
        var storage = new { sizeGb = 5, profile = SeaweedFSTestData.StorageProfileName };
        var tags = Array.Empty<string>();
        foreach (var body in new object[]
                 {
                     new { name = "media", resourceGroup = Case.Group.Name, storage, tags },
                     new
                     {
                         name = "media", resourceGroup = Case.Group.Name, spec = new { mode = "Replicated" }, storage,
                         tags
                     },
                     new
                     {
                         name = "media", resourceGroupId = Case.Group.Id,
                         spec = new { mode = "SingleNode", storage = new { sizeGb = 5, storageProfileId = Id() } },
                         tags,
                     },
                 })
        {
            using var response = await client.PostAsJsonAsync(SeaweedFSTestCase.Route, body, SeaweedFSTestCase.Json);
            Assert.True(
                response.StatusCode == HttpStatusCode.BadRequest,
                $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rolls_back_when_the_placement_is_rejected()
    {
        Case.Fakes.CreatePlacement = (
            request, _,
            _) => Task.FromResult<CreateResourceDeploymentOutcome>(
            new CreateResourceDeploymentError(new ResourcePlacementUnavailable(request.ResourceGroupId)));

        await AssertCreateRefusedAsync(
            Case.CreateBody(),
            HttpStatusCode.Conflict,
            "resource-deployments.placement-unavailable");
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_stops_before_writes_when_encryption_is_unavailable()
    {
        Case.Fakes.PrepareSecret = EncryptionUnavailable();

        await AssertCreateRefusedAsync(
            Case.CreateBody(),
            HttpStatusCode.ServiceUnavailable,
            "seaweedfs.encryption-unavailable");
        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(typeof(ManagedSecretEncryptionUnavailable), 503, "encryption-unavailable")]
    [InlineData(typeof(ManagedSecretReferenceRejected), 409, "secret-reference-rejected")]
    [InlineData(typeof(ManagedSecretChanged), 409, "secret-changed")]
    [InlineData(typeof(ManagedSecretUnavailable), 409, "secret-unavailable")]
    public async Task Create_rolls_back_every_credential_rejection(
        Type rejection,
        int status,
        string code)
    {
        Case.Fakes.CreateSecret = (
            _, _,
            _) => Task.FromResult(SecretFailure(rejection));

        await AssertCreateRefusedAsync(Case.CreateBody(), (HttpStatusCode)status, "seaweedfs." + code);
        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(typeof(PostgresManagedDatabaseUnavailable), 422, "metadata-postgres-unavailable")]
    [InlineData(typeof(PostgresManagedDatabaseIneligible), 422, "metadata-postgres-ineligible")]
    [InlineData(typeof(PostgresManagedDatabaseChanged), 409, "metadata-postgres-changed")]
    [InlineData(typeof(PostgresManagedDatabaseProtectionUnavailable), 503, "metadata-protection-unavailable")]
    [InlineData(typeof(PostgresManagedDatabaseReference), 409, "metadata-postgres-changed")]
    public async Task Create_rolls_back_every_metadata_rejection_and_a_claim_on_another_cluster(
        Type claimed,
        int status,
        string code)
    {
        Case.Fakes.ClaimMetadata = (
            _, _,
            _) => Task.FromResult<ClaimPostgresManagedDatabaseOutcome>(
            claimed == typeof(PostgresManagedDatabaseUnavailable)
                ? new PostgresManagedDatabaseUnavailable()
                :
                claimed == typeof(PostgresManagedDatabaseIneligible)
                    ?
                    new PostgresManagedDatabaseIneligible(PostgresManagedDatabaseIneligibility.SynchronousHaRequired)
                    : claimed == typeof(PostgresManagedDatabaseChanged)
                        ? new PostgresManagedDatabaseChanged()
                        : claimed == typeof(PostgresManagedDatabaseProtectionUnavailable)
                            ? new PostgresManagedDatabaseProtectionUnavailable()
                            : new PostgresManagedDatabaseReference(Id(), Id(), "metadata", "login"));
        var body = Case.CreateBody() with
        {
            Mode = SeaweedFSMode.Replicated, Metadata = new SeaweedFSMetadataSpec("shared-ha"),
        };

        await AssertCreateRefusedAsync(body, (HttpStatusCode)status, "seaweedfs." + code);
        await AssertNothingCreatedAsync();
    }

    // Read

    [Fact]
    public async Task Get_returns_the_owned_instance_with_its_placement()
    {
        var instance = await Case.SeedInstanceAsync();

        var dto = Assert.IsType<SeaweedFSServiceDto>((await GetAsync(Case.TenantId, instance.Id)).Value);

        Assert.Equal(instance.Name, dto.Name);
        Assert.Equal(SeaweedFSLifecycleState.Active, dto.Lifecycle);
        Assert.NotNull(dto.Placement);
        Assert.Null(dto.GitOps);
    }

    [Fact]
    public async Task Get_hides_missing_foreign_and_deleted_instances()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSNotFound>((await GetAsync(Case.TenantId, Id())).Value);
        Assert.IsType<SeaweedFSNotFound>((await GetAsync(Id(), instance.Id)).Value);
        await SetLifecycleAsync(instance, new DeletedSeaweedFSLifecycle(Clock.Now.UtcDateTime));
        Assert.IsType<SeaweedFSNotFound>((await GetAsync(Case.TenantId, instance.Id)).Value);
    }

    [Fact]
    public async Task List_filters_pages_and_isolates_tenants()
    {
        foreach (var name in new[] { "media-b", "archive", "media-a" })
            await Case.SeedInstanceAsync(name);

        var all = await ListAsync(new ListSeaweedFSRequest(Case.TenantId));
        Assert.Equal(["archive", "media-a", "media-b"], all.Items.Select(item => item.Name));
        Assert.All(all.Items, item => Assert.NotNull(item.Placement));

        var second = await ListAsync(new ListSeaweedFSRequest(Case.TenantId, PageNumber: 2, PageSize: 2));
        Assert.Equal((3L, 2, 2), (second.TotalCount, second.PageNumber, second.PageSize));
        Assert.Equal("media-b", Assert.Single(second.Items).Name);

        // The search is a literal, case-insensitive prefix.
        var searched = await ListAsync(new ListSeaweedFSRequest(Case.TenantId, " MEDIA "));
        Assert.Equal(["media-a", "media-b"], searched.Items.Select(item => item.Name));
        Assert.Empty((await ListAsync(new ListSeaweedFSRequest(Case.TenantId, "m.*"))).Items);

        Assert.Equal(
            3,
            (await ListAsync(new ListSeaweedFSRequest(Case.TenantId, ResourceGroupId: Case.Group.Id))).TotalCount);
        Assert.Empty((await ListAsync(new ListSeaweedFSRequest(Case.TenantId, ResourceGroupId: Id()))).Items);
        Assert.Empty((await ListAsync(new ListSeaweedFSRequest(Id()))).Items);
    }

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, false, 4, 12)]
    [InlineData(SeaweedFSMode.Replicated, false, 15, 36)]
    [InlineData(SeaweedFSMode.Replicated, true, 12, 33)]
    public async Task Capacity_reports_pods_and_storage_for_the_topology(
        SeaweedFSMode mode,
        bool existing,
        long instances,
        long storageGb)
    {
        var outcome = await Case.Create<GetSeaweedFSCapacityHandler>()
            .HandleAsync(new GetSeaweedFSCapacityRequest(mode, 10, Case.TenantId, existing));
        Assert.Equal(new GetSeaweedFSCapacityOutcome(storageGb, instances), outcome);
    }

    // Administrator credential

    [Theory]
    [InlineData(TenantRole.Owner, true)]
    [InlineData(TenantRole.Admin, true)]
    [InlineData(TenantRole.Member, false)]
    [InlineData(TenantRole.Viewer, false)]
    public async Task Administrator_credential_requires_an_admin_and_audits_only_a_reveal(TenantRole role, bool allowed)
    {
        var instance = await Case.SeedInstanceAsync();
        await Case.SetRoleAsync(role);
        using var client = Case.CreateClient();

        // The request pipeline enforces the declared permission before the handler runs.
        using var response = await client.GetAsync(SeaweedFSTestCase.Route + instance.Id + "/credentials");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == (allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden), body);
        if (!allowed)
            Assert.Contains(SeaweedFSPermissions.CredentialsRead, body, StringComparison.Ordinal);
        Assert.Equal(allowed ? 1 : 0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Administrator_credential_is_hidden_for_missing_and_inactive_instances()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(Id())).Value);
        using var deleted = await SeaweedFSTestCase.DeleteAsync(Case.CreateClient(), instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(instance.Id)).Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Administrator_credential_failures_are_not_audited()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSCredentialFailure>((await CredentialsAsync(instance.Id, SecretUnavailable())).Value);
        Assert.IsType<SeaweedFSCredentialFailure>((await CredentialsAsync(instance.Id, SecretWithoutKeys())).Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Administrator_credential_is_withheld_when_the_instance_changes_during_the_reveal()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        var read = Case.Service<ReadManagedSecret>();
        ReadManagedSecret racing = async (
            tenant, owner,
            ct) =>
        {
            var values = await read(tenant, owner, ct);
            using var raced = await SeaweedFSTestCase.ChangeAsync(
                client,
                instance.Name,
                new { tags = new[] { "raced" } });
            Assert.Equal(HttpStatusCode.Accepted, raced.StatusCode);
            return values;
        };

        Assert.Equal(SeaweedFSConflict.Revision, (await CredentialsAsync(instance.Id, racing)).Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    internal static ReadManagedSecret SecretUnavailable() => (
        _, _,
        _) => Task.FromResult<ReadManagedSecretOutcome>(new ManagedSecretUnavailable());

    internal static ReadManagedSecret SecretWithoutKeys() => (
        _, _,
        _) => Task.FromResult<ReadManagedSecretOutcome>(
        new ManagedSecretValues(
            Id(),
            "credential",
            ManagedSecretKubernetesType.Opaque,
            1,
            ImmutableDictionary<string, string>.Empty));

    internal static PrepareManagedSecret EncryptionUnavailable() => (_, _) =>
        Task.FromResult<PrepareManagedSecretOutcome>(new ManagedSecretEncryptionUnavailable());

    internal static RequestExactResourceDeploymentApply ApplyRejected() => (
        request, _,
        _) => Task.FromResult<ResourceDeploymentMutationOutcome>(
        new ResourceDeploymentMutationError(
            new ResourceDeploymentChanged(request.ResourceId, request.ResourceDeploymentId)));

    internal static ManagedSecretMutationOutcome SecretFailure(Type type) =>
        type == typeof(ManagedSecretEncryptionUnavailable) ? new ManagedSecretEncryptionUnavailable() :
        type == typeof(ManagedSecretReferenceRejected) ? new ManagedSecretReferenceRejected() :
        type == typeof(ManagedSecretChanged) ? new ManagedSecretChanged() : new ManagedSecretUnavailable();

    private async Task<JsonElement> AssertCreateRefusedAsync(
        CreateSeaweedFSServiceRequestBody body,
        HttpStatusCode status,
        string code)
    {
        using var client = Case.CreateClient();
        using var response = await client.PostAsJsonAsync(SeaweedFSTestCase.Route, body, SeaweedFSTestCase.Json);
        var problem = await SeaweedFSTestCase.ReadAsync<JsonElement>(response, status);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    private Task<GetSeaweedFSServiceOutcome> GetAsync(string tenantId, string id) => Case
        .Create<GetSeaweedFSServiceHandler>()
        .HandleAsync(new GetSeaweedFSServiceRequest(id, tenantId));

    // The list reads its scope from the resolved tenant, which the Mediator pipeline sets before the handler.
    private Task<ListSeaweedFSOutcome> ListAsync(ListSeaweedFSRequest request)
    {
        Case.Service<ITenantContextAccessor>().Current = new TenantContext(
            request.TenantId,
            "Test tenant",
            TenantRole.Owner,
            ResourceGroupRoles.None);
        return Case.Create<ListSeaweedFSHandler>().HandleAsync(request);
    }

    private Task<GetSeaweedFSCredentialsOutcome> CredentialsAsync(string id, params object[] replacements) => Case
        .Create<GetSeaweedFSCredentialsHandler>(replacements)
        .HandleAsync(new GetSeaweedFSCredentialsRequest(id, Case.TenantId, Case.User));

    private Task SetLifecycleAsync(SeaweedFSService instance, SeaweedFSLifecycle lifecycle) =>
        Case.Instances.ReplaceOneAsync(item => item.Id == instance.Id, instance with { Lifecycle = lifecycle });

    private async Task AssertNothingCreatedAsync() => Assert.All(
        await Case.CountCreatedDocumentsAsync(),
        item => Assert.Equal(0, item.Count));
}
