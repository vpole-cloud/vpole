// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SourceBuilds.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The groups that build-configuration and connection writers record, read back under the resource-group read
///     scope. Each writer records the groups its resource stored, so a timeline reader without them sees the subject
///     redacted and the resource's own timeline empty: a configuration in its WebService's group, a connection in both its groups,
///     and the connection's source and destination in their stored groups also when they are no longer registered.
/// </summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class AuditWriterRedactionTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string History = "/api/v1/audit-records";

    private readonly TestResourceGroupAccess groupAccess = new();
    private ResourceGroup groupA = null!;
    private ResourceGroup groupB = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        groupA = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("group-a"));
        groupB = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("group-b"));
    }

    [Fact]
    public async Task A_configuration_record_is_redacted_outside_its_web_services_group()
    {
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(groupB.Id, Data.TenantId, "built", GuardedAction.NewId()));
        var configuration = SourceBuildConfigurationFactory.Create(
            Data.TenantId,
            groupB.Id,
            "built-build",
            ObjectId.GenerateNewId().ToString(),
            service.Id,
            new SourceBuildRecipe("FROM scratch"),
            new ManualSourceBuildConfigurationOrigin(Data.UserId),
            SourceBuildConfigurationFactory.DefaultOptions);
        await Fixture.DbContext.SourceBuildConfigurations.InsertOneAsync(configuration);
        using (var deleted = await Client.DeleteAsync($"/api/v1/source-build-configurations/{configuration.Id}"))
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());

        // The tenant history is a tenant-wide view; the stored group decides who reads the configuration's timeline.
        var record = Assert.Single((await PageAsync(History)).Items);
        Assert.Equal(
            new AuditSubjectDto("pole/source-build-configuration", configuration.Id, "built-build", groupB.Id),
            Assert.Single(record.Subjects));

        groupAccess.Select(Data.TenantId, groupB.Id);
        Assert.Single((await PageAsync(Timeline("pole/source-build-configuration", configuration.Id))).Items);

        groupAccess.Select(Data.TenantId, groupA.Id);
        Assert.Empty((await PageAsync(Timeline("pole/source-build-configuration", configuration.Id))).Items);
    }

    [Fact]
    public async Task A_connection_record_shows_the_connection_only_to_readers_of_both_groups()
    {
        // Neither resource is registered: the writer names them by ID and still records their stored groups.
        var source = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(groupA.Id, Data.TenantId, "source", GuardedAction.NewId()));
        var destination = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            groupB.Id,
            "destination",
            ObjectId.GenerateNewId().ToString());
        var connection = await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            "audited",
            source.Id,
            groupA.Id,
            destination.Id,
            groupB.Id);
        using (var deleted = await Client.DeleteAsync($"/api/v1/resource-connections/{connection.Name}"))
            Assert.True(deleted.StatusCode == HttpStatusCode.Accepted, await deleted.Content.ReadAsStringAsync());

        // The tenant history is a tenant-wide view that shows every subject as recorded.
        Assert.Equal(
            [
                new AuditSubjectDto("pole/web-service", source.Id, source.Id, groupA.Id),
                new AuditSubjectDto("pole/redis", destination.Id, destination.Id, groupB.Id),
                new AuditSubjectDto("pole/resource-connection", connection.Id, "audited", groupA.Id),
            ],
            Assert.Single((await PageAsync(History)).Items).Subjects);

        groupAccess.Select(Data.TenantId, groupA.Id, groupB.Id);
        Assert.Single((await PageAsync(Timeline("pole/resource-connection", connection.Id))).Items);

        // A reader of the source's group alone sees the source, not the destination or the connection.
        groupAccess.Select(Data.TenantId, groupA.Id);
        var sourceTimeline = Timeline("pole/web-service", source.Id);
        using (var response = await Client.GetAsync(sourceTimeline))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(connection.Id, body);
            Assert.DoesNotContain(destination.Id, body);
            Assert.DoesNotContain(groupB.Id, body);
        }

        Assert.Equal(
            [
                new AuditSubjectDto("pole/web-service", source.Id, source.Id, groupA.Id),
                new AuditSubjectDto("pole/redis", null, null, null, true),
                new AuditSubjectDto("pole/resource-connection", null, null, null, true),
            ],
            Assert.Single((await PageAsync(sourceTimeline)).Items).Subjects);
        Assert.Empty((await PageAsync(Timeline("pole/resource-connection", connection.Id))).Items);

        // The destination's group alone shows the destination's timeline but never the connection.
        groupAccess.Select(Data.TenantId, groupB.Id);
        Assert.Equal(
            [
                new AuditSubjectDto("pole/web-service", null, null, null, true),
                new AuditSubjectDto("pole/redis", destination.Id, destination.Id, groupB.Id),
                new AuditSubjectDto("pole/resource-connection", null, null, null, true),
            ],
            Assert.Single((await PageAsync(Timeline("pole/redis", destination.Id))).Items).Subjects);
        Assert.Empty((await PageAsync(Timeline("pole/resource-connection", connection.Id))).Items);
    }

    private async Task<AuditRecordPage> PageAsync(string route)
    {
        using var response = await Client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
        return (await response.Content.ReadFromJsonAsync<AuditRecordPage>())!;
    }

    private static string Timeline(string type, string id) =>
        $"/api/v1/audit-records/resource?resourceType={Uri.EscapeDataString(type)}&resourceId={id}";
}
