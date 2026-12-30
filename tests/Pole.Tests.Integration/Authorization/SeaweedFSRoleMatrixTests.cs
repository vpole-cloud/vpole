// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class SeaweedFSRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "reveal service administrator credentials",
                "GET",
                $"/api/v1/seaweedfs/{ServicePlaceholder}/credentials",
                SeaweedFSPermissions.CredentialsRead,
                TenantRole.Admin),
            new GuardedAction(
                "reveal bucket credentials",
                "GET",
                $"/api/v1/seaweedfs/{ServicePlaceholder}/buckets/{BucketPlaceholder}/credentials",
                SeaweedFSPermissions.CredentialsRead,
                TenantRole.Admin),
            new GuardedAction(
                "rotate bucket credentials",
                "POST",
                $"/api/v1/seaweedfs/{ServicePlaceholder}/buckets/{BucketPlaceholder}/rotate-credentials",
                SeaweedFSPermissions.CredentialsRotate,
                TenantRole.Admin,
                new { expectedRevision = 1 }),
            new GuardedAction(
                "list services",
                "GET",
                "/api/v1/seaweedfs?pageNumber=1&pageSize=10",
                SeaweedFSPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "estimate capacity",
                "GET",
                "/api/v1/seaweedfs/capacity?mode=SingleNode&sizeGb=10",
                SeaweedFSPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "list buckets",
                "GET",
                $"/api/v1/seaweedfs/{ServicePlaceholder}/buckets",
                SeaweedFSPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "update service tags",
                "PUT",
                $"/api/v1/seaweedfs/{ServiceName}",
                SeaweedFSPermissions.Write,
                TenantRole.Member,
                new { tags = new[] { "role-matrix" } }),
            new GuardedAction(
                "restore service",
                "POST",
                $"/api/v1/seaweedfs/{ServiceName}/restore",
                SeaweedFSPermissions.Write,
                TenantRole.Member),
            new GuardedAction(
                "erase service",
                "POST",
                $"/api/v1/seaweedfs/{ServiceName}/erase",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "erase bucket",
                "POST",
                $"/api/v1/seaweedfs/{ServicePlaceholder}/buckets/{BucketPlaceholder}/erase",
                SeaweedFSPermissions.Delete,
                TenantRole.Member,
                new { expectedRevision = 1 }),
            new GuardedAction(
                "delete service",
                "DELETE",
                $"/api/v1/seaweedfs/{ServiceName}",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "read the connections of a deletion",
                "GET",
                $"/api/v1/seaweedfs/{ServiceName}/deletion",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
        };

    private const string ServiceName = "role-matrix";
    private const string ServicePlaceholder = "{service}";
    private const string BucketPlaceholder = "{bucket}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    // The pipeline answers 404 for an unknown instance before the permission check, so routes target a seeded one.
    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var (service, bucket) = await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, group.Id, ServiceName);
        return action with
        {
            Route = action.Route
                .Replace(ServicePlaceholder, service.Id, StringComparison.Ordinal)
                .Replace(BucketPlaceholder, bucket.Id, StringComparison.Ordinal),
        };
    }
}
