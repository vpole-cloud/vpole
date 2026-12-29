// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.FSharp.Core;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Credentials;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.Postgres.Tests.Integration.Infrastructure;

public static class PostgresTestData
{
    public const string TenantId = "507f1f77bcf86cd799439011";
    public const string DefaultDeploymentTargetId = "507f1f77bcf86cd799439098";
    public const string DefaultStorageProfileId = "507f1f77bcf86cd799439099";
    public const string DefaultStorageProfile = "standard";
    public const string DefaultComputeProfileId = "507f1f77bcf86cd799439097";

    /// <summary>A user's request for a cluster of one instance with 10 GiB, in the default scope of the group.</summary>
    public static CreatePostgres CreatePostgres(
        string resourceGroup,
        string name = "postgres-main",
        string password = "postgres-secret",
        int instances = 1,
        PostgresReplicationMode mode = PostgresReplicationMode.Asynchronous,
        string storageProfile = DefaultStorageProfile,
        string? computeProfile = null,
        string? isolationScope = null) => new(
        TenantId,
        name,
        resourceGroup,
        17,
        FSharpOption<int>.Some(instances),
        FSharpOption<int>.Some(10),
        storageProfile,
        FSharpOption<PostgresReplicationMode>.Some(mode),
        isolationScope is null ? null : FSharpOption<string>.Some(isolationScope),
        computeProfile is null ? null : FSharpOption<string>.Some(computeProfile),
        new PostgresPassword(password));

    /// <summary>The same request over HTTP.</summary>
    public static CreatePostgresClusterRequestBody CreateBody(
        string resourceGroup,
        string name = "postgres-main",
        string password = "postgres-secret") => new(
        name,
        resourceGroup,
        17,
        FSharpOption<int>.Some(1),
        null,
        new CreatePostgresClusterStorage(FSharpOption<int>.Some(10), DefaultStorageProfile),
        null,
        password);

    public static CurrentUser User { get; } = new(TestPlatformDefaults.UserId, TestPlatformDefaults.UserEmail);

    public static StorageProfile
        SeedStorageProfile(
            string id = DefaultStorageProfileId,
            string storageClassName = "standard",
            bool isEnabled = true,
            bool isDefault = true) => StorageProfileFactory.Create(
        technicalName: id == DefaultStorageProfileId ? DefaultStorageProfile : "storage-" + id,
        "Standard",
        "Default test storage",
        StorageMediaType.SSD,
        StoragePerformanceTier.Standard,
        isEnabled,
        isDefault,
        [StorageProfileTargetMapping.Create(DefaultDeploymentTargetId, storageClassName)],
        [ResourceTypeId.Create("pole/postgresql")],
        StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
        StorageProfileSizeLimits.Create(1, 100),
        StorageProfileFactory.DefaultOptions with { Id = id });

    public static ComputeProfile SeedComputeProfile(
        string id = DefaultComputeProfileId,
        long requestedCpuMillis = 250,
        long requestedMemoryMi = 256,
        long limitCpuMillis = 1000,
        long limitMemoryMi = 1024,
        bool isDefault = true) => ComputeProfileFactory.Create(
        "profile-" + id,
        "Default",
        "Default test compute profile",
        ComputeProfileResourceRequirements.Create(
            ComputeProfileResourceQuantity.Create(requestedCpuMillis, requestedMemoryMi),
            ComputeProfileResourceQuantity.Create(limitCpuMillis, limitMemoryMi)),
        ComputeArchitecture.Any,
        [],
        [ResourceTypeId.Create("pole/postgresql")],
        AllTenantsComputeProfileAccess.Create(),
        [ComputeProfileTargetMapping.Create(DefaultDeploymentTargetId)],
        isEnabled: true,
        isDefault,
        new ComputeProfileFactory.CreateOptions(id, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

    public static ResourceGroup SeedResourceGroup(string name = "alpha", string tenantId = TenantId) =>
        ResourceGroupFactory.Create(
            tenantId,
            name,
            $"{name} description",
            ResourceGroupFactory.DefaultCreateOptions with
            {
                Tags = ImmutableHashSet.Create("seed"),
            });
}
