// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

/// <summary>What a command gets for the compute profile it chose, by name, by accepted ID or by default.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class ComputeProfileChoiceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string Standard = "standard";
    private const string Closed = "closed-to-tenant";
    private const string Disabled = "disabled";
    private const string OtherType = "other-resource-type";

    [Fact]
    public async Task A_new_workload_gets_the_profile_it_chose()
    {
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var (target, profiles) = await SeedAsync(host);
        var choose = host.GetRequiredService<ChooseComputeProfile>();

        foreach (var choice in new ComputeProfileChoice[]
                 {
                     new NamedComputeProfile(Standard), new AcceptedComputeProfile(profiles[Standard]),
                     new DefaultComputeProfile(),
                 })
            Assert.Equal(
                profiles[Standard],
                Assert.IsType<ResolvedComputeProfile>((await choose(Request(choice, target))).Value).ComputeProfileId);
    }

    [Theory]
    [InlineData("Not a name")]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData(Closed)]
    [InlineData(Disabled)]
    [InlineData(OtherType)]
    public async Task Every_name_that_the_tenant_cannot_use_gets_the_same_answer(string name)
    {
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var (target, profiles) = await SeedAsync(host);
        var request = Request(new NamedComputeProfile(name), target);

        Assert.Equal(
            new NamedComputeProfileUnavailable(name),
            (await host.GetRequiredService<ChooseComputeProfile>()(request)).Value);
        Assert.Equal(
            new NamedComputeProfileUnavailable(name),
            (await host.GetRequiredService<ChangeComputeProfile>()(profiles[Standard], request)).Value);
    }

    [Fact]
    public async Task An_accepted_profile_and_a_missing_target_keep_their_exact_reason()
    {
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var (target, profiles) = await SeedAsync(host);
        var choose = host.GetRequiredService<ChooseComputeProfile>();

        AssertUnavailable(
            ComputeProfileUnavailableReason.TenantNotAllowed,
            await choose(Request(new AcceptedComputeProfile(profiles[Closed]), target)));
        AssertUnavailable(
            ComputeProfileUnavailableReason.DeploymentTargetNotConfigured,
            await choose(Request(new NamedComputeProfile(Standard), ObjectId.GenerateNewId().ToString())));
    }

    [Fact]
    public async Task A_workload_keeps_its_profile_even_when_it_is_closed_now()
    {
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var (target, profiles) = await SeedAsync(host);
        var change = host.GetRequiredService<ChangeComputeProfile>();

        foreach (var choice in new ComputeProfileChoice[]
                 {
                     new NamedComputeProfile(Closed), new AcceptedComputeProfile(profiles[Closed]),
                     new DefaultComputeProfile(),
                 })
            Assert.IsType<ComputeProfileKept>((await change(profiles[Closed], Request(choice, target))).Value);

        var changed = await change(profiles[Closed], Request(new NamedComputeProfile(Standard), target));
        Assert.Equal(profiles[Standard], Assert.IsType<ResolvedComputeProfile>(changed.Value).ComputeProfileId);
    }

    private async Task<(string TargetId, Dictionary<string, string> ProfileIds)> SeedAsync(
        ComputeProfilePersistenceTestHost host)
    {
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var ids = new Dictionary<string, string>();
        foreach (var profile in new[]
                 {
                     ComputeProfileTestData.CreateProfile(target.Id, isDefault: true, technicalName: Standard),
                     ComputeProfileTestData.CreateProfile(
                         target.Id,
                         tenantAccess: SelectedTenantsComputeProfileAccess.Create(
                             [ComputeProfileTestData.OtherTenantId]),
                         technicalName: Closed),
                     ComputeProfileTestData.CreateProfile(target.Id, isEnabled: false, technicalName: Disabled),
                     ComputeProfileTestData.CreateProfile(
                         target.Id,
                         resourceTypes: [ResourceTypeId.Create("pole/redis")],
                         technicalName: OtherType),
                 })
            ids[profile.TechnicalName] = Assert.IsType<ComputeProfile>(
                    (await host.GetRequiredService<PersistCreatedComputeProfile>()(profile, TestAuditActors.User))
                    .Value)
                .Id;
        return (target.Id, ids);
    }

    private static ChooseComputeProfileRequest Request(ComputeProfileChoice choice, string targetId) => new(
        choice,
        targetId,
        ComputeProfileTestData.TenantId,
        ResourceTypeId.Create("pole/web-service"));

    private static void
        AssertUnavailable(ComputeProfileUnavailableReason expected, ChooseComputeProfileOutcome outcome) =>
        Assert.Equal(
            expected,
            Assert.IsType<ComputeProfileUnavailable>(Assert.IsType<ComputeProfileResolutionError>(outcome.Value).Value)
                .Reason);
}
