// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.StorageProfiles.Primitives;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.SeaweedFS.Domain;
using Pole.Workloads;
using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;

public static class SeaweedFSTestData
{
    public const string DefaultDeploymentTargetId = "507f1f77bcf86cd799439098";
    public const string DefaultStorageProfileId = "507f1f77bcf86cd799439099";
    public const string DefaultComputeProfileId = "507f1f77bcf86cd799439097";
    public const string StorageProfileName = "storage-" + DefaultStorageProfileId;
    public const string ComputeProfileName = "profile-" + DefaultComputeProfileId;

    public static CreateSeaweedFSServiceRequestBody CreateBody(string resourceGroupId, string name) => new(
        name,
        resourceGroupId,
        ValidSeaweedFSSpec(),
        ImmutableHashSet<string>.Empty);

    public static SeaweedFSSpecDto ValidSeaweedFSSpec() => new(
        SeaweedFSMode.SingleNode,
        new SeaweedFSStorageDto(5, DefaultStorageProfileId));

    public static StorageProfile SeedStorageProfile(
        string id = DefaultStorageProfileId,
        string storageClassName = "standard",
        bool isEnabled = true,
        bool isDefault = true) => StorageProfileFactory.Create(
        technicalName: StorageProfileName,
        "Standard",
        "Default test storage",
        StorageMediaType.SSD,
        StoragePerformanceTier.Standard,
        isEnabled,
        isDefault,
        [StorageProfileTargetMapping.Create(DefaultDeploymentTargetId, storageClassName)],
        [ResourceTypeId.Create("pole/seaweedfs")],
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
        ComputeProfileName,
        "Default",
        "Default test compute profile",
        ComputeProfileResourceRequirements.Create(
            ComputeProfileResourceQuantity.Create(requestedCpuMillis, requestedMemoryMi),
            ComputeProfileResourceQuantity.Create(limitCpuMillis, limitMemoryMi)),
        ComputeArchitecture.Any,
        [],
        [ResourceTypeId.Create("pole/seaweedfs")],
        AllTenantsComputeProfileAccess.Create(),
        [ComputeProfileTargetMapping.Create(DefaultDeploymentTargetId)],
        isEnabled: true,
        isDefault,
        new ComputeProfileFactory.CreateOptions(id, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

    public static ResourceGroup SeedResourceGroup(string tenantId, string name = "alpha") =>
        ResourceGroupFactory.Create(
            tenantId,
            name,
            $"{name} description",
            ResourceGroupFactory.DefaultCreateOptions with
            {
                Tags = ImmutableHashSet.Create("seed"),
            });
}
