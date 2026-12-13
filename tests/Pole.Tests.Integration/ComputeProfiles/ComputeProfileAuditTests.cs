// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Endpoints;
using Pole.Features.ComputeProfiles.Application.Validation;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class ComputeProfileAuditTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Profiles = "/api/v1/platform/compute-profiles";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(TestData.SeedDeploymentTarget().AttestForTests());
    }

    // Target mapping validation reaches the cluster; these tests cover only what the persister records.
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.RemoveAll<ValidateComputeProfileTargetMappings>();
        services.AddSingleton<ValidateComputeProfileTargetMappings>((_, _) =>
            Task.FromResult<ValidateComputeProfileTargetMappingsOutcome>(new ComputeProfileTargetMappingsValid()));
    }

    [Fact]
    public async Task Creating_a_default_records_the_profile_and_the_demoted_default_for_the_admin()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var response = await Client.PostAsJsonAsync(Profiles, CreateBody(isDefault: true));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var profile = (await response.Content.ReadFromJsonAsync<ComputeProfileDto>())!;
        var created = Assert.Single(await Records("pole/compute-profile.created"));
        var demoted = Assert.Single(await Records("pole/compute-profile.updated"));
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), created.Actor);
        Assert.Equal(created.Actor, demoted.Actor);
        Assert.Equal(created.CorrelationId, demoted.CorrelationId);
        Assert.Equal(("pole/compute-profile", profile.Id, "Audited"), Subject(created));
        Assert.Contains(new AuditChangeRecord("isDefault", new AuditChangeValuesRecord(null, "true")), created.Changes);
        Assert.Contains(
            new AuditChangeRecord("requests.cpu", new AuditChangeValuesRecord(null, "250m")),
            created.Changes);
        Assert.Contains(new AuditChangeRecord("allowedResourceTypes", null), created.Changes);
        Assert.Contains(new AuditChangeRecord("targetMappings", null), created.Changes);
        Assert.Equal(TestData.DefaultComputeProfileId, demoted.Subjects[0].Id);
        Assert.Equal(
            [new AuditChangeRecord("isDefault", new AuditChangeValuesRecord("true", "false"))],
            demoted.Changes);
    }

    [Fact]
    public async Task Update_records_changed_values_and_an_unchanged_update_records_nothing()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var profile = await CreateAsync();

        using var unchanged = await Client.PutAsJsonAsync($"{Profiles}/{profile.Id}", UpdateBody(profile, "Audited"));
        using var renamed = await Client.PutAsJsonAsync($"{Profiles}/{profile.Id}", UpdateBody(profile, "Renamed"));
        using var stale = await Client.PutAsJsonAsync($"{Profiles}/{profile.Id}", UpdateBody(profile, "Stale"));

        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var updated = Assert.Single(await Records("pole/compute-profile.updated"));
        Assert.Equal(("pole/compute-profile", profile.Id, "Renamed"), Subject(updated));
        Assert.Equal(
            [new AuditChangeRecord("displayName", new AuditChangeValuesRecord("Audited", "Renamed"))],
            updated.Changes);
    }

    [Fact]
    public async Task Delete_records_once_and_a_refused_delete_records_nothing()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var profile = await CreateAsync();

        using var refused = await Client.DeleteAsync($"{Profiles}/{TestData.DefaultComputeProfileId}?revision=1");
        using var deleted = await Client.DeleteAsync($"{Profiles}/{profile.Id}?revision={profile.Revision}");
        using var repeated = await Client.DeleteAsync($"{Profiles}/{profile.Id}?revision={profile.Revision}");

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, repeated.StatusCode);
        var record = Assert.Single(await Records("pole/compute-profile.deleted"));
        Assert.Equal(("pole/compute-profile", profile.Id, "Audited"), Subject(record));
        Assert.Empty(record.Changes);
    }

    private async Task<ComputeProfileDto> CreateAsync()
    {
        using var response = await Client.PostAsJsonAsync(Profiles, CreateBody(isDefault: false));
        Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ComputeProfileDto>())!;
    }

    private Task<List<PlatformAuditRecord>> Records(string actionId) =>
        Fixture.Database.PlatformAuditRecordsAsync(actionId);

    private static (string, string, string) Subject(PlatformAuditRecord record) =>
        (record.Subjects[0].Type, record.Subjects[0].Id, record.Subjects[0].Name);

    private static CreateComputeProfileRequestBody CreateBody(bool isDefault) => new(
        "audited-profile",
        "Audited",
        "",
        Resources(),
        "Any",
        [],
        ["pole/web-service"],
        new ComputeProfileTenantAccessRequestBody("all-tenants", []),
        [new ComputeProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, [], [], [], [], null)],
        IsEnabled: true,
        IsDefault: isDefault);

    private static UpdateComputeProfileRequestBody UpdateBody(ComputeProfileDto profile, string displayName) => new(
        displayName,
        "",
        Resources(),
        "Any",
        [],
        ["pole/web-service"],
        new ComputeProfileTenantAccessRequestBody("all-tenants", []),
        [new ComputeProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, [], [], [], [], null)],
        IsEnabled: true,
        IsDefault: false,
        profile.Revision);

    private static ComputeResourceRequirementsRequestBody Resources() => new(
        new ComputeResourceValuesRequestBody(250, 256),
        new ComputeResourceValuesRequestBody(1000, 1024));
}
