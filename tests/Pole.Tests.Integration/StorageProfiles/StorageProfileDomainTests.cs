// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.StorageProfiles.Domain;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

public sealed class StorageProfileDomainTests
{
    private const string FirstTargetId = "507f1f77bcf86cd799439096";
    private const string SecondTargetId = "507f1f77bcf86cd799439097";

    private static readonly DateTime CreatedAtUtc = new(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Factory_NormalizesMappings_StartsRevision_AndRoundTripsBson()
    {
        var profile = CreateProfile(
        [
            StorageProfileTargetMapping.Create(SecondTargetId, "second-fast"),
            StorageProfileTargetMapping.Create(FirstTargetId, "first-standard"),
        ]);

        Assert.Equal(1, profile.Revision);
        Assert.Equal(
            [FirstTargetId, SecondTargetId],
            profile.TargetMappings.Select(mapping => mapping.DeploymentTargetId).ToArray());

        var document = profile.ToBsonDocument();
        Assert.Equal(2, document["MediaType"].AsInt32);
        Assert.Equal(2, document["PerformanceTier"].AsInt32);
        Assert.Equal(0, document["TenantAccess"].AsBsonDocument["Mode"].AsInt32);

        var roundTripped = BsonSerializer.Deserialize<StorageProfile>(profile.ToBson());
        Assert.Equal(profile.Id, roundTripped.Id);
        Assert.Equal(profile.Revision, roundTripped.Revision);
        Assert.Equal(profile.TargetMappings, roundTripped.TargetMappings);
        Assert.True(profile.AllowedResourceTypes.SetEquals(roundTripped.AllowedResourceTypes));
        Assert.Equal(profile.TenantAccess.Mode, roundTripped.TenantAccess.Mode);
    }

    [Fact]
    public void Factory_RejectsDuplicateTargetMappings()
    {
        Assert.Throws<ArgumentException>(() => CreateProfile(
        [
            StorageProfileTargetMapping.Create(FirstTargetId, "first-standard"),
            StorageProfileTargetMapping.Create(FirstTargetId, "first-fast"),
        ]));
    }

    [Fact]
    public void Reconfigure_NoOpPreservesRevision_AndPreservesEveryFixedValue()
    {
        var profile = CreateProfile([StorageProfileTargetMapping.Create(FirstTargetId, "first-standard")]);

        var unchanged = profile.Reconfigure(
            profile.DisplayName,
            profile.Description,
            profile.IsEnabled,
            profile.IsDefault,
            profile.TargetMappings.Reverse(),
            profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            profile.TenantAccess,
            profile.SizeLimits,
            CreatedAtUtc.AddMinutes(1));
        Assert.Same(profile, unchanged);

        var updated = profile.Reconfigure(
            "Renamed",
            "Changed description",
            isEnabled: true,
            isDefault: true,
            [
                StorageProfileTargetMapping.Create(FirstTargetId, "first-standard"),
                StorageProfileTargetMapping.Create(SecondTargetId, "second-fast"),
            ],
            [ResourceTypeId.Create("pole/redis")],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.SelectedTenants, [SecondTargetId]),
            StorageProfileSizeLimits.Create(5, 50),
            CreatedAtUtc.AddMinutes(1));
        Assert.Equal(profile.Revision + 1, updated.Revision);
        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal(StorageProfileSizeLimits.Create(5, 50), updated.SizeLimits);
        Assert.Equal(profile.Id, updated.Id);
        Assert.Equal(profile.TechnicalName, updated.TechnicalName);
        Assert.Equal(profile.MediaType, updated.MediaType);
        Assert.Equal(profile.PerformanceTier, updated.PerformanceTier);
        Assert.Equal(profile.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.Contains(profile.TargetMappings[0], updated.TargetMappings);
        Assert.True(profile.HasSameFixedValues(updated));
    }

    [Fact]
    public void Reconfigure_AddsAndRemovesMappings_ButRejectsAChangedOne()
    {
        var kept = StorageProfileTargetMapping.Create(FirstTargetId, "first-standard");
        var added = StorageProfileTargetMapping.Create(SecondTargetId, "second-fast");
        var changed = StorageProfileTargetMapping.Create(FirstTargetId, "first-fast");
        var profile = CreateProfile([kept]);

        Assert.Equal([kept, added], Remap(profile, added, kept));
        Assert.Equal([added], Remap(profile, added));
        Assert.Equal([FirstTargetId], profile.ChangedTargetMappings([changed, added]));
        Assert.Throws<ArgumentException>(() => Remap(profile, changed));
    }

    [Fact]
    public void TargetMappings_TreatTheSameIdInUpperCaseAsTheSameTarget()
    {
        const string target = "507f1f77bcf86cd7994390ab";
        var mapping = StorageProfileTargetMapping.Create(target, "standard");
        var profile = CreateProfile([mapping]);
        var upper = target.ToUpperInvariant();

        Assert.Equal([mapping], Remap(profile, StorageProfileTargetMapping.Create(upper, "standard")));
        Assert.Equal([target], profile.ChangedTargetMappings([StorageProfileTargetMapping.Create(upper, "fast")]));
        Assert.Throws<ArgumentException>(() => Remap(
            profile,
            mapping,
            StorageProfileTargetMapping.Create(upper, "standard")));
    }

    [Fact]
    public void HasSameFixedValues_DetectsEveryChangedFixedValue()
    {
        var profile = CreateProfile([StorageProfileTargetMapping.Create(FirstTargetId, "first-standard")]);
        StorageProfile[] changed =
        [
            profile with { Id = ObjectId.GenerateNewId().ToString() },
            profile with { TechnicalName = "renamed" },
            profile with { MediaType = StorageMediaType.HDD },
            profile with { PerformanceTier = StoragePerformanceTier.Standard },
            profile with { TargetMappings = [StorageProfileTargetMapping.Create(FirstTargetId, "first-fast")] },
        ];

        Assert.All(changed, replacement => Assert.False(profile.HasSameFixedValues(replacement)));
    }

    private static IReadOnlyList<StorageProfileTargetMapping> Remap(
        StorageProfile profile,
        params StorageProfileTargetMapping[] mappings) => profile.Reconfigure(
            profile.DisplayName,
            profile.Description,
            profile.IsEnabled,
            profile.IsDefault,
            mappings,
            profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            profile.TenantAccess,
            profile.SizeLimits,
            CreatedAtUtc.AddMinutes(1))
        .TargetMappings;

    private static StorageProfile CreateProfile(IEnumerable<StorageProfileTargetMapping> targetMappings) =>
        StorageProfileFactory.Create(
            technicalName: "storage-" + ObjectId.GenerateNewId(),
            "Domain test",
            "Domain test profile",
            StorageMediaType.SSD,
            StoragePerformanceTier.Fast,
            isEnabled: true,
            isDefault: false,
            targetMappings,
            [ResourceTypeId.Create("third-party/widget")],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            StorageProfileSizeLimits.Create(1, 100),
            new StorageProfileFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), CreatedAtUtc));
}
