// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Tenants.Domain;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>Real Mongo-backed bucket handlers; only the dependency under failure is replaced.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSBucketHandlerTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const string CredentialsRead = "pole/seaweedfs-bucket.credentials-read";

    private static string Id() => ObjectId.GenerateNewId().ToString();

    // List

    [Fact]
    public async Task List_returns_retained_buckets_and_hides_deleted_ones()
    {
        var instance = await Case.SeedInstanceAsync();
        var active = await Case.SeedBucketAsync(instance.Id, "active");
        var retained = await Case.SeedBucketAsync(instance.Id, "retained");
        var deleted = await Case.SeedBucketAsync(instance.Id, "deleted");
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(retained)).Value);
        await Case.Buckets.ReplaceOneAsync(
            item => item.Id == deleted.Id,
            deleted with { Lifecycle = new DeletedSeaweedFSLifecycle(Clock.Now.UtcDateTime), ReservesName = false });
        var other = await Case.SeedInstanceAsync("other");
        await Case.SeedBucketAsync(other.Id, "elsewhere");

        var list = Assert.IsType<SeaweedFSBucketList>((await ListAsync(Case.TenantId, instance.Id)).Value);

        Assert.Equal(
            [(active.Id, SeaweedFSLifecycleState.Active), (retained.Id, SeaweedFSLifecycleState.Deleting)],
            list.Items.OrderBy(item => item.Id, StringComparer.Ordinal).Select(item => (item.Id, item.Lifecycle)));
    }

    [Fact]
    public async Task List_hides_missing_foreign_and_deleted_instances()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSNotFound>((await ListAsync(Case.TenantId, Id())).Value);
        Assert.IsType<SeaweedFSNotFound>((await ListAsync(Id(), instance.Id)).Value);
        await Case.Instances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Lifecycle = new DeletedSeaweedFSLifecycle(Clock.Now.UtcDateTime) });
        Assert.IsType<SeaweedFSNotFound>((await ListAsync(Case.TenantId, instance.Id)).Value);
    }

    // Create

    [Fact]
    public async Task Create_writes_the_bucket_its_credential_the_instance_revision_and_one_event()
    {
        var instance = await Case.SeedInstanceAsync();

        var created = Assert.IsType<SeaweedFSBucketDto>((await CreateAsync(instance.Id)).Value);

        Assert.Equal((1L, SeaweedFSLifecycleState.Active), (created.Revision, created.Lifecycle));
        Assert.Equal(instance.Revision + 1, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(1, await Case.CountChangesAsync());
        var secret = await ReadSecretAsync(instance.Id, created.Id);
        Assert.Equal((created.SecretId, 1L), (secret.SecretId, secret.Version));
    }

    [Fact]
    public async Task Create_rejects_a_duplicate_name_only_in_the_same_instance()
    {
        var instance = await Case.SeedInstanceAsync();
        await Case.SeedBucketAsync(instance.Id);
        Assert.Equal(SeaweedFSConflict.BucketNameTaken, (await CreateAsync(instance.Id)).Value);
        Assert.Equal(1, await CountBucketsAsync(instance.Id));
        Assert.Equal(instance.Revision + 1, (await Case.LoadInstanceAsync(instance.Id)).Revision);

        var other = await Case.SeedInstanceAsync("other");
        Assert.IsType<SeaweedFSBucketDto>((await CreateAsync(other.Id)).Value);
    }

    [Fact]
    public async Task Create_requires_an_owned_active_instance()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSNotFound>((await CreateAsync(Id())).Value);
        using var deleted = await SeaweedFSTestCase.DeleteAsync(Case.CreateClient(), instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Assert.Equal(SeaweedFSConflict.Lifecycle, (await CreateAsync(instance.Id)).Value);
        Assert.Equal(0, await CountBucketsAsync(instance.Id));
    }

    [Fact]
    public async Task Create_stops_before_writes_when_encryption_is_unavailable()
    {
        var instance = await Case.SeedInstanceAsync();
        Assert.IsType<SeaweedFSCredentialFailure>(
            (await CreateAsync(instance.Id, SeaweedFSServiceHandlerTests.EncryptionUnavailable())).Value);
        await AssertNoBucketAsync(instance);
    }

    [Theory]
    [InlineData(typeof(ManagedSecretEncryptionUnavailable))]
    [InlineData(typeof(ManagedSecretReferenceRejected))]
    [InlineData(typeof(ManagedSecretChanged))]
    [InlineData(typeof(ManagedSecretUnavailable))]
    public async Task Create_rolls_back_every_credential_rejection(Type rejection)
    {
        var instance = await Case.SeedInstanceAsync();
        Case.Fakes.CreateSecret = (
            _, _,
            _) => Task.FromResult(SeaweedFSServiceHandlerTests.SecretFailure(rejection));
        Assert.IsType<SeaweedFSCredentialFailure>((await CreateAsync(instance.Id)).Value);
        await AssertNoBucketAsync(instance);
    }

    [Fact]
    public async Task Create_rolls_back_when_the_deployment_changed()
    {
        var instance = await Case.SeedInstanceAsync();
        var outcome = await CreateAsync(instance.Id, RejectedApply());
        Assert.Equal(SeaweedFSConflict.DeploymentChanged, outcome.Value);
        await AssertNoBucketAsync(instance);
    }

    // Delete and restore

    [Fact]
    public async Task Delete_retains_the_bucket_and_restore_reactivates_it_before_the_deadline()
    {
        var instance = await Case.SeedInstanceAsync();
        var bucket = await Case.SeedBucketAsync(instance.Id);

        var deleted = Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Assert.Equal((SeaweedFSLifecycleState.Deleting, 2L), (deleted.Lifecycle, deleted.Revision));
        Assert.Equal(Clock.Now.UtcDateTime.AddSeconds(1), deleted.DeletionDeadlineUtc);

        var restored = Assert.IsType<SeaweedFSBucketDto>((await RestoreAsync(bucket, 2)).Value);
        Assert.Equal((SeaweedFSLifecycleState.Active, 3L), (restored.Lifecycle, restored.Revision));
        Assert.Null(restored.DeletionDeadlineUtc);
        Assert.Equal(instance.Revision + 3, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(3, await Case.CountChangesAsync());
    }

    [Fact]
    public async Task Restore_is_rejected_while_active_and_from_the_deadline()
    {
        var bucket = await SeedAsync();
        Assert.Equal(SeaweedFSConflict.RestoreUnavailable, (await RestoreAsync(bucket, 1)).Value);
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Clock.Now = Clock.Now.AddSeconds(1);
        Assert.Equal(SeaweedFSConflict.RestoreUnavailable, (await RestoreAsync(bucket, 2)).Value);
    }

    [Fact]
    public async Task Erase_ends_the_restore_time_and_a_repeat_changes_nothing()
    {
        var instance = await Case.SeedInstanceAsync();
        var bucket = await Case.SeedBucketAsync(instance.Id);
        Assert.Equal(SeaweedFSConflict.EraseUnavailable, (await EraseAsync(bucket, 1)).Value);
        var deleted = Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Clock.Now = Clock.Now.AddMilliseconds(500);

        var erased = Assert.IsType<SeaweedFSBucketDto>((await EraseAsync(bucket, 2)).Value);

        Assert.Equal((SeaweedFSLifecycleState.Deleting, 3L), (erased.Lifecycle, erased.Revision));
        Assert.Equal(Clock.Now.UtcDateTime, erased.DeletionDeadlineUtc);
        Assert.Equal(
            deleted.DeletionRequestedAtUtc!.Value,
            erased.DeletionRequestedAtUtc!.Value,
            TimeSpan.FromMilliseconds(1));
        var (revision, changes, records) = ((await Case.LoadInstanceAsync(instance.Id)).Revision,
            await Case.CountChangesAsync(), (await Case.AuditRecordsAsync()).Count);

        // The first request changed the revision, so its repetition has to read the bucket again.
        Assert.Equal(SeaweedFSConflict.Revision, (await EraseAsync(bucket, 2)).Value);
        Assert.Equal(3, Assert.IsType<SeaweedFSBucketDto>((await EraseAsync(bucket, 3)).Value).Revision);
        Assert.Equal(SeaweedFSConflict.RestoreUnavailable, (await RestoreAsync(bucket, 3)).Value);

        Assert.Equal(revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(changes, await Case.CountChangesAsync());
        Assert.Equal(records, (await Case.AuditRecordsAsync()).Count);
    }

    [Fact]
    public async Task Erase_of_an_earlier_deletion_is_refused_after_a_restore()
    {
        var bucket = await SeedAsync();
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Assert.IsType<SeaweedFSBucketDto>((await RestoreAsync(bucket, 2)).Value);
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket with { Revision = 3 })).Value);
        var deleted = await Case.LoadBucketAsync(bucket.Id);

        Assert.Equal(SeaweedFSConflict.Revision, (await EraseAsync(bucket, 2)).Value);

        Assert.Equal(deleted, await Case.LoadBucketAsync(bucket.Id));
    }

    [Fact]
    public async Task A_bucket_of_a_deleted_instance_is_erased_only_with_the_instance()
    {
        var instance = await Case.SeedInstanceAsync();
        var bucket = await Case.SeedBucketAsync(instance.Id);
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        using var client = Case.CreateClient();
        using var deleted = await SeaweedFSTestCase.DeleteAsync(client, instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);

        Assert.Equal(SeaweedFSConflict.Lifecycle, (await EraseAsync(bucket, 2)).Value);

        Assert.Equal(2, (await Case.LoadBucketAsync(bucket.Id)).Revision);
    }

    // Credential rotation

    [Fact]
    public async Task Rotate_replaces_the_credential_version_and_advances_both_revisions()
    {
        var bucket = await SeedAsync();
        var before = await ReadSecretAsync(bucket.SeaweedFSId, bucket.Id);

        var rotated = Assert.IsType<SeaweedFSBucketDto>((await RotateAsync(bucket)).Value);

        Assert.Equal(2, rotated.Revision);
        Assert.Equal(4, (await Case.LoadInstanceAsync(bucket.SeaweedFSId)).Revision);
        var after = await ReadSecretAsync(bucket.SeaweedFSId, bucket.Id);
        Assert.Equal((before.SecretId, 2L), (after.SecretId, after.Version));
        Assert.NotEqual(before.Values[SeaweedFSCredentials.SecretKey], after.Values[SeaweedFSCredentials.SecretKey]);
    }

    [Fact]
    public async Task Rotate_fails_without_changes_when_the_credential_cannot_be_read_or_encrypted()
    {
        var bucket = await SeedAsync();
        Assert.IsType<SeaweedFSCredentialFailure>(
            (await RotateAsync(bucket, SeaweedFSServiceHandlerTests.SecretUnavailable())).Value);
        Assert.IsType<SeaweedFSCredentialFailure>(
            (await RotateAsync(bucket, SeaweedFSServiceHandlerTests.EncryptionUnavailable())).Value);
        await AssertUnchangedAsync(bucket);
    }

    [Theory]
    [InlineData(typeof(ManagedSecretEncryptionUnavailable))]
    [InlineData(typeof(ManagedSecretReferenceRejected))]
    [InlineData(typeof(ManagedSecretChanged))]
    [InlineData(typeof(ManagedSecretUnavailable))]
    public async Task Rotate_rolls_back_every_credential_rejection(Type rejection)
    {
        var bucket = await SeedAsync();
        RotateManagedSecret reject = (
            _, _,
            _) => Task.FromResult(SeaweedFSServiceHandlerTests.SecretFailure(rejection));
        Assert.IsType<SeaweedFSCredentialFailure>((await RotateAsync(bucket, reject)).Value);
        await AssertUnchangedAsync(bucket);
    }

    [Fact]
    public async Task Rotate_reports_a_lifecycle_conflict_for_a_purged_bucket_whose_credential_is_gone()
    {
        var bucket = await SeedAsync();
        await Case.Buckets.ReplaceOneAsync(
            item => item.Id == bucket.Id,
            bucket with { Lifecycle = new DeletedSeaweedFSLifecycle(Clock.Now.UtcDateTime), ReservesName = false });
        Assert.Equal(
            SeaweedFSConflict.Lifecycle,
            (await RotateAsync(bucket, SeaweedFSServiceHandlerTests.SecretUnavailable())).Value);
    }

    // Rules shared by every mutation of an existing bucket

    [Theory]
    [InlineData("delete")]
    [InlineData("restore")]
    [InlineData("erase")]
    [InlineData("rotate")]
    public async Task Mutations_hide_missing_and_foreign_buckets(string operation)
    {
        var bucket = await SeedAsync();
        var other = await Case.SeedInstanceAsync("other");
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Case.TenantId, bucket.SeaweedFSId, Id(), 1));
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Case.TenantId, Id(), bucket.Id, 1));
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Case.TenantId, other.Id, bucket.Id, 1));
        Assert.IsType<SeaweedFSNotFound>(await MutateAsync(operation, Id(), bucket.SeaweedFSId, bucket.Id, 1));
        await AssertUnchangedAsync(bucket);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("restore")]
    [InlineData("erase")]
    [InlineData("rotate")]
    public async Task Mutations_reject_a_stale_revision(string operation)
    {
        var bucket = await SeedAsync();
        Assert.Equal(
            SeaweedFSConflict.Revision,
            await MutateAsync(operation, Case.TenantId, bucket.SeaweedFSId, bucket.Id, 2));
        await AssertUnchangedAsync(bucket);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("rotate")]
    public async Task Mutations_reject_a_bucket_that_is_already_being_deleted(string operation)
    {
        var bucket = await SeedAsync();
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Assert.Equal(
            SeaweedFSConflict.Lifecycle,
            await MutateAsync(operation, Case.TenantId, bucket.SeaweedFSId, bucket.Id, 2));
    }

    // Reveal

    [Theory]
    [InlineData(TenantRole.Owner, true)]
    [InlineData(TenantRole.Admin, true)]
    [InlineData(TenantRole.Member, false)]
    [InlineData(TenantRole.Viewer, false)]
    public async Task Bucket_credential_requires_an_admin_and_audits_only_a_reveal(TenantRole role, bool allowed)
    {
        var bucket = await SeedAsync();
        await Case.SetRoleAsync(role);
        using var client = Case.CreateClient();

        // The request pipeline enforces the declared permission before the handler runs.
        using var response = await client.GetAsync(
            SeaweedFSTestCase.Route + bucket.SeaweedFSId + "/buckets/" + bucket.Id + "/credentials");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == (allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden), body);
        if (!allowed)
            Assert.Contains(SeaweedFSPermissions.CredentialsRead, body, StringComparison.Ordinal);
        Assert.Equal(allowed ? 1 : 0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Bucket_credential_is_hidden_for_missing_and_inactive_owners()
    {
        var bucket = await SeedAsync();
        var sibling = await Case.SeedBucketAsync(bucket.SeaweedFSId, "sibling");
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(Id(), bucket.Id)).Value);
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(bucket.SeaweedFSId, Id())).Value);
        Assert.IsType<SeaweedFSBucketDto>((await DeleteAsync(bucket)).Value);
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(bucket.SeaweedFSId, bucket.Id)).Value);

        var instance = await Case.LoadInstanceAsync(bucket.SeaweedFSId);
        using var deleted = await SeaweedFSTestCase.DeleteAsync(Case.CreateClient(), instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Assert.IsType<SeaweedFSNotFound>((await CredentialsAsync(instance.Id, sibling.Id)).Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Bucket_credential_failures_are_not_audited()
    {
        var bucket = await SeedAsync();
        foreach (var read in new[]
                 {
                     SeaweedFSServiceHandlerTests.SecretUnavailable(), SeaweedFSServiceHandlerTests.SecretWithoutKeys()
                 })
            Assert.IsType<SeaweedFSCredentialFailure>(
                (await CredentialsAsync(bucket.SeaweedFSId, bucket.Id, read)).Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    [Fact]
    public async Task Bucket_credential_is_withheld_when_it_is_rotated_during_the_reveal()
    {
        var bucket = await SeedAsync();
        var read = Case.Service<ReadManagedSecret>();
        ReadManagedSecret racing = async (
            tenant, owner,
            ct) =>
        {
            var values = await read(tenant, owner, ct);
            Assert.IsType<SeaweedFSBucketDto>((await RotateAsync(bucket)).Value);
            return values;
        };

        var outcome = await CredentialsAsync(bucket.SeaweedFSId, bucket.Id, racing);

        Assert.Equal(SeaweedFSConflict.Revision, outcome.Value);
        Assert.Equal(0, await Case.CountAuditRecordsAsync(CredentialsRead));
    }

    private async Task<SeaweedFSBucket> SeedAsync() => await Case.SeedBucketAsync((await Case.SeedInstanceAsync()).Id);

    private SeaweedFSInstanceChanges RejectedApply() =>
        Case.Create<SeaweedFSInstanceChanges>(SeaweedFSServiceHandlerTests.ApplyRejected());

    private SeaweedFSBucketMutations Mutations(object[] replacements) =>
        Case.Create<SeaweedFSBucketMutations>(replacements);

    private Task<ListSeaweedFSBucketsOutcome> ListAsync(string tenantId, string instanceId) => Case
        .Create<ListSeaweedFSBucketsHandler>()
        .HandleAsync(new ListSeaweedFSBucketsRequest(instanceId, tenantId));

    private Task<CreateSeaweedFSBucketOutcome> CreateAsync(string instanceId, params object[] replacements) => Case
        .Create<CreateSeaweedFSBucketHandler>(Mutations(replacements))
        .HandleAsync(new CreateSeaweedFSBucketRequest(instanceId, new("assets"), Case.TenantId, Case.User));

    private Task<DeleteSeaweedFSBucketOutcome> DeleteAsync(SeaweedFSBucket bucket) => Case
        .Create<DeleteSeaweedFSBucketHandler>()
        .HandleAsync(
            new DeleteSeaweedFSBucketRequest(bucket.SeaweedFSId, bucket.Id, bucket.Revision, Case.TenantId, Case.User));

    private Task<RestoreSeaweedFSBucketOutcome> RestoreAsync(SeaweedFSBucket bucket, long revision) => Case
        .Create<RestoreSeaweedFSBucketHandler>()
        .HandleAsync(
            new RestoreSeaweedFSBucketRequest(bucket.SeaweedFSId, bucket.Id, new(revision), Case.TenantId, Case.User));

    private Task<EraseSeaweedFSBucketOutcome> EraseAsync(SeaweedFSBucket bucket, long revision) => Case
        .Create<EraseSeaweedFSBucketHandler>()
        .HandleAsync(
            new EraseSeaweedFSBucketRequest(bucket.SeaweedFSId, bucket.Id, new(revision), Case.TenantId, Case.User));

    private Task<RotateSeaweedFSBucketCredentialsOutcome> RotateAsync(
        SeaweedFSBucket bucket,
        params object[] replacements) => Case.Create<RotateSeaweedFSBucketCredentialsHandler>(Mutations(replacements))
        .HandleAsync(
            new RotateSeaweedFSBucketCredentialsRequest(
                bucket.SeaweedFSId,
                bucket.Id,
                new(bucket.Revision),
                Case.TenantId,
                Case.User));

    private async Task<object?> MutateAsync(
        string operation,
        string tenantId,
        string instanceId,
        string bucketId,
        long revision) => operation switch
    {
        "delete" => (await Case.Create<DeleteSeaweedFSBucketHandler>()
            .HandleAsync(new DeleteSeaweedFSBucketRequest(instanceId, bucketId, revision, tenantId, Case.User))).Value,
        "restore" => (await Case.Create<RestoreSeaweedFSBucketHandler>()
                .HandleAsync(
                    new RestoreSeaweedFSBucketRequest(instanceId, bucketId, new(revision), tenantId, Case.User)))
            .Value,
        "erase" => (await Case.Create<EraseSeaweedFSBucketHandler>()
                .HandleAsync(new EraseSeaweedFSBucketRequest(instanceId, bucketId, new(revision), tenantId, Case.User)))
            .Value,
        "rotate" => (await Case.Create<RotateSeaweedFSBucketCredentialsHandler>()
                .HandleAsync(
                    new RotateSeaweedFSBucketCredentialsRequest(
                        instanceId,
                        bucketId,
                        new(revision),
                        tenantId,
                        Case.User)))
            .Value,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private Task<GetSeaweedFSBucketCredentialsOutcome> CredentialsAsync(
        string instanceId,
        string bucketId,
        params object[] replacements) => Case.Create<GetSeaweedFSBucketCredentialsHandler>(replacements)
        .HandleAsync(new GetSeaweedFSBucketCredentialsRequest(instanceId, bucketId, Case.TenantId, Case.User));

    private async Task<ManagedSecretValues> ReadSecretAsync(string instanceId, string bucketId) =>
        Assert.IsType<ManagedSecretValues>(
            (await Case.Service<ReadManagedSecret>()(
                Case.TenantId,
                SeaweedFSCredentials.BucketOwner(instanceId, bucketId),
                default)).Value);

    private Task<long> CountBucketsAsync(string instanceId) =>
        Case.Buckets.CountDocumentsAsync(item => item.TenantId == Case.TenantId && item.SeaweedFSId == instanceId);

    private async Task AssertNoBucketAsync(SeaweedFSService instance)
    {
        Assert.Equal(0, await CountBucketsAsync(instance.Id));
        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(0, await Case.CountChangesAsync());
    }

    private async Task AssertUnchangedAsync(SeaweedFSBucket expected)
    {
        Assert.Equal(expected, await Case.LoadBucketAsync(expected.Id));
        // Creating the bucket produced the only instance revision, event and credential version.
        Assert.Equal(3, (await Case.LoadInstanceAsync(expected.SeaweedFSId)).Revision);
        Assert.Equal(1, await Case.CountChangesAsync());
        Assert.Equal(1, (await ReadSecretAsync(expected.SeaweedFSId, expected.Id)).Version);
    }
}
