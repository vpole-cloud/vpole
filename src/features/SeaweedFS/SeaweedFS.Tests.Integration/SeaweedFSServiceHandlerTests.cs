// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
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
    private const string ChangedEvent = "pole.seaweedfs/v1/seaweedfs-service-changed";
    private const string CredentialsRead = "pole/seaweedfs.credentials-read";

    private static string Id() => ObjectId.GenerateNewId().ToString();

    // Create

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, 1)]
    [InlineData(SeaweedFSMode.Replicated, 3)]
    public async Task Create_persists_the_topology_and_its_fixed_replicas(SeaweedFSMode mode, int replicas)
    {
        var body = Case.CreateBody();
        var outcome = await CreateAsync(body with { Spec = body.Spec with { Mode = mode } });

        var response = Assert.IsType<CreateSeaweedFSServiceResponse>(outcome.Value);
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

        Assert.IsType<SeaweedFSServiceNameAlreadyExists>((await CreateAsync(Case.CreateBody())).Value);

        Assert.Equal(before, await Case.CountCreatedDocumentsAsync());
    }

    [Fact]
    public async Task Create_rejects_an_unknown_target()
    {
        var body = Case.CreateBody() with { Placement = new PlacementRequest(null, Id()) };
        Assert.IsType<DeploymentTargetNewWorkloadAdmissionError>((await CreateAsync(body)).Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rejects_an_unknown_compute_profile()
    {
        var outcome = await CreateAsync(Case.CreateBody() with { ComputeProfileId = Id() });
        Assert.IsType<ComputeProfileResolutionError>(outcome.Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rejects_a_runtime_class()
    {
        var resolve = Case.Service<ResolveComputeProfile>();
        ResolveComputeProfile withRuntimeClass = async (request, ct) =>
            Assert.IsType<ResolvedComputeProfile>((await resolve(request, ct)).Value) with { RuntimeClassName = "kata" };

        var outcome = await CreateAsync(Case.CreateBody(), withRuntimeClass);

        Assert.IsType<SeaweedFSRuntimeClassUnsupported>(outcome.Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rejects_an_unknown_storage_profile()
    {
        var body = Case.CreateBody();
        body = body with { Spec = body.Spec with { Storage = body.Spec.Storage with { StorageProfileId = Id() } } };
        Assert.IsType<StorageProfileResolutionError>((await CreateAsync(body)).Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rejects_an_unknown_resource_group()
    {
        var outcome = await CreateAsync(Case.CreateBody() with { ResourceGroupId = Id() });
        Assert.IsType<ResourceRegistrationMutationError>(outcome.Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_rolls_back_when_the_deployment_is_rejected()
    {
        CreateResourceDeployment reject = (
            request, _,
            _) => Task.FromResult<CreateResourceDeploymentOutcome>(
            new CreateResourceDeploymentError(new ResourcePlacementUnavailable(request.ResourceGroupId)));
        Assert.IsType<CreateResourceDeploymentError>((await CreateAsync(Case.CreateBody(), reject)).Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_returns_the_quota_rejection()
    {
        var outcome = await CreateAsync(Case.CreateBody(), new RejectingQuota());
        Assert.IsType<QuotaExecutionError>(outcome.Value);
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Create_stops_before_writes_when_encryption_is_unavailable()
    {
        Assert.IsType<ManagedSecretEncryptionUnavailable>(
            (await CreateAsync(Case.CreateBody(), EncryptionUnavailable())).Value);
        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(typeof(ManagedSecretEncryptionUnavailable))]
    [InlineData(typeof(ManagedSecretReferenceRejected))]
    [InlineData(typeof(ManagedSecretChanged))]
    [InlineData(typeof(ManagedSecretUnavailable))]
    public async Task Create_rolls_back_every_credential_rejection(Type rejection)
    {
        Case.Fakes.CreateSecret = (
            _, _,
            _) => Task.FromResult(SecretFailure(rejection));
        Assert.IsType(rejection, (await CreateAsync(Case.CreateBody())).Value);
        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(typeof(PostgresManagedDatabaseUnavailable), typeof(PostgresManagedDatabaseUnavailable))]
    [InlineData(typeof(PostgresManagedDatabaseIneligible), typeof(PostgresManagedDatabaseIneligible))]
    [InlineData(typeof(PostgresManagedDatabaseChanged), typeof(PostgresManagedDatabaseChanged))]
    [InlineData(
        typeof(PostgresManagedDatabaseProtectionUnavailable),
        typeof(PostgresManagedDatabaseProtectionUnavailable))]
    [InlineData(typeof(PostgresManagedDatabaseReference), typeof(PostgresManagedDatabaseChanged))]
    public async Task Create_rolls_back_every_metadata_rejection_and_a_claim_on_another_cluster(
        Type claimed,
        Type expected)
    {
        Case.Fakes.ClaimMetadata = (
            _, _,
            _) => Task.FromResult<ClaimPostgresManagedDatabaseOutcome>(
            claimed == typeof(PostgresManagedDatabaseUnavailable) ? new PostgresManagedDatabaseUnavailable() :
            claimed == typeof(PostgresManagedDatabaseIneligible) ? new PostgresManagedDatabaseIneligible(
                PostgresManagedDatabaseIneligibility.SynchronousHaRequired) :
            claimed == typeof(PostgresManagedDatabaseChanged) ? new PostgresManagedDatabaseChanged() :
            claimed == typeof(PostgresManagedDatabaseProtectionUnavailable)
                ? new PostgresManagedDatabaseProtectionUnavailable()
                : new PostgresManagedDatabaseReference(Id(), Id(), "metadata", "login"));
        var body = Case.CreateBody();
        body = body with
        {
            Spec = body.Spec with { Mode = SeaweedFSMode.Replicated, ExistingPostgresId = Id() }
        };

        Assert.IsType(expected, (await CreateAsync(body)).Value);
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

    // Update

    [Fact]
    public async Task Update_changes_tags_once_and_repeats_without_a_revision_or_event()
    {
        var instance = await Case.SeedInstanceAsync();

        var updated = Assert.IsType<SeaweedFSServiceDto>((await UpdateAsync(instance.Id, 1, "blue")).Value);
        Assert.Equal(2, updated.Revision);
        Assert.Equal(["blue"], updated.Tags);
        Assert.Equal(1, await Case.CountEventsAsync(ChangedEvent));

        var repeated = Assert.IsType<SeaweedFSServiceDto>((await UpdateAsync(instance.Id, 2, "blue")).Value);
        Assert.Equal(2, repeated.Revision);
        Assert.Equal(1, await Case.CountEventsAsync(ChangedEvent));
    }

    [Fact]
    public async Task Update_rolls_back_when_the_deployment_changed()
    {
        var instance = await Case.SeedInstanceAsync();
        var mutations = Case.Create<SeaweedFSServiceMutations>(Case.Create<SeaweedFSInstanceChanges>(ApplyRejected()));

        var outcome = await Case.Create<UpdateSeaweedFSServiceHandler>(mutations)
            .HandleAsync(new UpdateSeaweedFSServiceRequest(instance.Id, new(1, ["blue"]), Case.TenantId, Case.User));

        Assert.Equal(SeaweedFSConflict.DeploymentChanged, outcome.Value);
        await AssertUnchangedAsync(instance);
    }

    // Delete and restore

    [Fact]
    public async Task Delete_retains_the_instance_and_restore_reactivates_it_before_the_deadline()
    {
        var instance = await Case.SeedInstanceAsync();

        var deleted = Assert.IsType<SeaweedFSServiceDto>((await DeleteAsync(instance.Id, 1)).Value);
        Assert.Equal(SeaweedFSLifecycleState.Deleting, deleted.Lifecycle);
        // BSON dates keep milliseconds, while the response keeps the clock's full precision.
        Assert.Equal(Clock.Now.UtcDateTime.AddSeconds(1), deleted.DeletionDeadlineUtc);

        var restored = Assert.IsType<SeaweedFSServiceDto>((await RestoreAsync(instance.Id, 2)).Value);
        Assert.Equal((SeaweedFSLifecycleState.Active, 3L), (restored.Lifecycle, restored.Revision));
        Assert.Null(restored.DeletionDeadlineUtc);
        Assert.Equal(2, await Case.CountEventsAsync(ChangedEvent));
    }

    [Fact]
    public async Task Restore_is_rejected_while_active_and_from_the_deadline()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.Equal(SeaweedFSConflict.RestoreUnavailable, (await RestoreAsync(instance.Id, 1)).Value);
        Assert.IsType<SeaweedFSServiceDto>((await DeleteAsync(instance.Id, 1)).Value);
        Clock.Now = Clock.Now.AddSeconds(1);
        Assert.Equal(SeaweedFSConflict.RestoreUnavailable, (await RestoreAsync(instance.Id, 2)).Value);
    }

    // Rules shared by every instance mutation

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("restore")]
    public async Task Mutations_hide_missing_and_foreign_instances(string operation)
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Case.TenantId, Id(), 1));
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Id(), instance.Id, 1));
        await AssertUnchangedAsync(instance);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("restore")]
    public async Task Mutations_reject_a_stale_revision(string operation)
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.Equal(SeaweedFSConflict.Revision, await MutateAsync(operation, Case.TenantId, instance.Id, 2));
        await AssertUnchangedAsync(instance);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task Mutations_reject_an_instance_that_is_already_being_deleted(string operation)
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSServiceDto>((await DeleteAsync(instance.Id, 1)).Value);
        Assert.Equal(SeaweedFSConflict.Lifecycle, await MutateAsync(operation, Case.TenantId, instance.Id, 2));
    }

    [Fact]
    public async Task Mutations_require_a_placement()
    {
        var instance = await Case.SeedInstanceAsync();
        await Case.Collection<ResourceDeployment>("ResourceDeployments")
            .DeleteOneAsync(item => item.ResourceId == instance.Id);
        Assert.Equal(SeaweedFSConflict.PlacementUnavailable, (await UpdateAsync(instance.Id, 1, "blue")).Value);
        await AssertUnchangedAsync(instance);
    }

    [Fact]
    public async Task Mutations_require_a_registration()
    {
        var instance = await Case.SeedInstanceAsync();
        await Case.Collection<ResourceRegistration>("ResourceRegistrations")
            .DeleteOneAsync(item => item.ResourceId == instance.Id);
        Assert.Equal(SeaweedFSConflict.RegistrationUnavailable, (await UpdateAsync(instance.Id, 1, "blue")).Value);
        await AssertUnchangedAsync(instance);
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
        Assert.IsType<SeaweedFSServiceDto>((await DeleteAsync(instance.Id, 1)).Value);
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
        var read = Case.Service<ReadManagedSecret>();
        ReadManagedSecret racing = async (
            tenant, owner,
            ct) =>
        {
            var values = await read(tenant, owner, ct);
            Assert.IsType<SeaweedFSServiceDto>((await UpdateAsync(instance.Id, 1, "raced")).Value);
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

    private Task<CreateSeaweedFSServiceOutcome> CreateAsync(
        CreateSeaweedFSServiceRequestBody body,
        params object[] replacements) => Case.Create<CreateSeaweedFSServiceHandler>(replacements)
        .HandleAsync(new CreateSeaweedFSServiceRequest(body, Case.TenantId, Case.User));

    private Task<GetSeaweedFSServiceOutcome> GetAsync(string tenantId, string id) =>
        Case.Create<GetSeaweedFSServiceHandler>().HandleAsync(new GetSeaweedFSServiceRequest(id, tenantId));

    // The list reads its scope from the resolved tenant, which the Mediator pipeline sets before the handler.
    private Task<ListSeaweedFSOutcome> ListAsync(ListSeaweedFSRequest request)
    {
        Case.Service<ITenantContextAccessor>().Current =
            new TenantContext(request.TenantId, "Test tenant", TenantRole.Owner, ResourceGroupRoles.None);
        return Case.Create<ListSeaweedFSHandler>().HandleAsync(request);
    }

    private Task<UpdateSeaweedFSServiceOutcome> UpdateAsync(
        string id,
        long revision,
        string tag) => Case.Create<UpdateSeaweedFSServiceHandler>()
        .HandleAsync(new UpdateSeaweedFSServiceRequest(id, new(revision, [tag]), Case.TenantId, Case.User));

    private Task<DeleteSeaweedFSServiceOutcome> DeleteAsync(string id, long revision) =>
        Case.Create<DeleteSeaweedFSServiceHandler>()
            .HandleAsync(new DeleteSeaweedFSServiceRequest(id, revision, Case.TenantId, Case.User));

    private Task<RestoreSeaweedFSServiceOutcome> RestoreAsync(string id, long revision) =>
        Case.Create<RestoreSeaweedFSServiceHandler>()
            .HandleAsync(new RestoreSeaweedFSServiceRequest(id, new(revision), Case.TenantId, Case.User));

    private async Task<object?> MutateAsync(
        string operation,
        string tenantId,
        string id,
        long revision) => operation switch
    {
        "update" => (await Case.Create<UpdateSeaweedFSServiceHandler>()
            .HandleAsync(new UpdateSeaweedFSServiceRequest(id, new(revision, ["changed"]), tenantId, Case.User))).Value,
        "delete" => (await Case.Create<DeleteSeaweedFSServiceHandler>()
            .HandleAsync(new DeleteSeaweedFSServiceRequest(id, revision, tenantId, Case.User))).Value,
        "restore" => (await Case.Create<RestoreSeaweedFSServiceHandler>()
            .HandleAsync(new RestoreSeaweedFSServiceRequest(id, new(revision), tenantId, Case.User))).Value,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private Task<GetSeaweedFSCredentialsOutcome> CredentialsAsync(string id, params object[] replacements) =>
        Case.Create<GetSeaweedFSCredentialsHandler>(replacements)
            .HandleAsync(new GetSeaweedFSCredentialsRequest(id, Case.TenantId, Case.User));

    private Task SetLifecycleAsync(SeaweedFSService instance, SeaweedFSLifecycle lifecycle) =>
        Case.Instances.ReplaceOneAsync(item => item.Id == instance.Id, instance with { Lifecycle = lifecycle });

    private async Task AssertNothingCreatedAsync() =>
        Assert.All(await Case.CountCreatedDocumentsAsync(), item => Assert.Equal(0, item.Count));

    private async Task AssertUnchangedAsync(SeaweedFSService expected)
    {
        var actual = await Case.LoadInstanceAsync(expected.Id);
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Lifecycle, actual.Lifecycle);
        Assert.True(expected.Tags.SetEquals(actual.Tags));
        Assert.Equal(0, await Case.CountEventsAsync(ChangedEvent));
        Assert.DoesNotContain(
            await Case.AuditRecordsAsync(),
            record => record.ActionId is "pole/seaweedfs.updated" or "pole/seaweedfs.deletion-requested"
                or "pole/seaweedfs.restored");
    }

    private sealed class RejectingQuota : IQuotaAdmissionExecutor
    {
        public Task<TOutcome> ExecuteOutcomeAsync<TSpec, TOutcome>(
            ExecuteQuotaAdmissionRequest<TSpec, TOutcome> request,
            CancellationToken cancellationToken = default)
            where TOutcome : notnull => Task.FromResult(
            request.QuotaError(
                new QuotaExecutionError(
                    new QuotaReservationError(new QuotaExceeded(SeaweedFSServiceCountQuota.QuotaKey, 1, 1, 1)))));
    }
}
