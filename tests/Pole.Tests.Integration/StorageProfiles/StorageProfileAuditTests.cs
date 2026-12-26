// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Endpoints;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Pole.Observability;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

[Collection(IntegrationTestCollection.Global4)]
public sealed class StorageProfileAuditTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture, IntegrationSchemaProfile.StorageCatalog)
{
    private const string Namespace = "pole/storage-profile";
    private const string CorrelationId = "0123456789abcdef0123456789abcdef";
    private static readonly UserAuditActorRecord Actor = new(TestAuditActors.UserId, null);

    [Fact]
    public async Task Creating_a_default_records_the_profile_and_the_demoted_default()
    {
        // The request pipeline pushes one correlation ID per request; the Mediator call has none of its own.
        StorageProfileDto created;
        using (TraceContext.Push(TraceContext.Create(correlationId: CorrelationId)))
            created = await CreateAsync(isDefault: true);

        var record = Assert.Single(await Records($"{Namespace}.created"));
        var demoted = Assert.Single(await Records($"{Namespace}.updated"));
        Assert.Equal(Actor, record.Actor);
        Assert.Equal(record.Actor, demoted.Actor);
        Assert.Equal(CorrelationId, record.CorrelationId);
        Assert.Equal(record.CorrelationId, demoted.CorrelationId);
        Assert.Equal((Namespace, created.Id, "Audited SSD"), Subject(record));
        Assert.Contains(Value("isDefault", null, "true"), record.Changes);
        Assert.Contains(Value("mediaType", null, "SSD"), record.Changes);
        Assert.Contains(Value("sizeLimits.maxSizeGb", null, "100"), record.Changes);
        Assert.Contains(new AuditChangeRecord("targetMappings", null), record.Changes);
        Assert.Contains(new AuditChangeRecord("tenantAccess", null), record.Changes);
        Assert.Equal(TestData.DefaultStorageProfileId, demoted.Subjects[0].Id);
        Assert.Equal([Value("isDefault", "true", "false")], demoted.Changes);
    }

    [Fact]
    public async Task Update_records_changed_values_and_an_unchanged_or_stale_update_records_nothing()
    {
        var created = await CreateAsync(isDefault: false);

        var unchanged = await Mediator.Send(
            new UpdateStorageProfileRequest(
                created.Id,
                UpdateBody(created.Revision, "Audited SSD"),
                TestAuditActors.CurrentUser));
        var renamed = await Mediator.Send(
            new UpdateStorageProfileRequest(
                created.Id,
                UpdateBody(created.Revision, "Renamed SSD"),
                TestAuditActors.CurrentUser));
        var stale = await Mediator.Send(
            new UpdateStorageProfileRequest(
                created.Id,
                UpdateBody(created.Revision, "Stale SSD"),
                TestAuditActors.CurrentUser));

        Assert.IsType<StorageProfileDto>(unchanged.AssertSuccess().Value);
        Assert.IsType<StorageProfileDto>(renamed.AssertSuccess().Value);
        Assert.IsType<StorageProfileRevisionConflict>(stale.AssertSuccess().Value);
        var record = Assert.Single(await Records($"{Namespace}.updated"));
        Assert.Equal((Namespace, created.Id, "Renamed SSD"), Subject(record));
        Assert.Equal([Value("displayName", "Audited SSD", "Renamed SSD")], record.Changes);
    }

    [Fact]
    public async Task Deletion_is_recorded_once_and_a_rejected_one_records_nothing()
    {
        var created = await CreateAsync(isDefault: false);

        var stale = await Delete(created.Revision + 1);
        var deleted = await Delete(created.Revision);
        var repeated = await Delete(created.Revision);

        Assert.IsType<StorageProfileRevisionConflict>(stale.AssertSuccess().Value);
        Assert.IsType<StorageProfileDeleted>(deleted.AssertSuccess().Value);
        Assert.IsType<StorageProfileNotFound>(repeated.AssertSuccess().Value);
        var record = Assert.Single(await Records($"{Namespace}.deleted"));
        Assert.Equal(Actor, record.Actor);
        Assert.Equal((Namespace, created.Id, "Audited SSD"), Subject(record));
        Assert.Empty(record.Changes);

        Task<MediatorResult<DeleteStorageProfileOutcome>> Delete(long revision) => Mediator.Send(
            new DeleteStorageProfileRequest(created.Id, revision, TestAuditActors.CurrentUser));
    }

    private async Task<StorageProfileDto> CreateAsync(bool isDefault)
    {
        var outcome = await Mediator.Send(
            new CreateStorageProfileRequest(
                new CreateStorageProfileRequestBody(
                    "storage-" + ObjectId.GenerateNewId(),
                    "Audited SSD",
                    "Audited storage",
                    "SSD",
                    "Fast",
                    IsEnabled: true,
                    IsDefault: isDefault,
                    [new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "fast")],
                    ["third-party/widget"],
                    new StorageProfileTenantAccessDto("AllTenants", []),
                    new StorageProfileSizeLimitsDto(1, 100)),
                TestAuditActors.CurrentUser));
        return Assert.IsType<StorageProfileDto>(outcome.AssertSuccess().Value);
    }

    private Task<List<PlatformAuditRecord>> Records(string actionId) =>
        Fixture.Database.PlatformAuditRecordsAsync(actionId);

    private static UpdateStorageProfileRequestBody UpdateBody(long revision, string displayName) => new(
        displayName,
        "Audited storage",
        IsEnabled: true,
        IsDefault: false,
        [new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "fast")],
        ["third-party/widget"],
        new StorageProfileTenantAccessDto("AllTenants", []),
        new StorageProfileSizeLimitsDto(1, 100),
        revision);

    private static (string, string, string) Subject(PlatformAuditRecord record) =>
        (record.Subjects[0].Type, record.Subjects[0].Id, record.Subjects[0].Name);

    private static AuditChangeRecord Value(
        string field,
        string? before,
        string? after) => new(field, new AuditChangeValuesRecord(before, after));
}
