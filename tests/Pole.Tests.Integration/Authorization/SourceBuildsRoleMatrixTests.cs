// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class SourceBuildsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    private const string WebServicePlaceholder = "{web-service}";
    private const string ConfigurationPlaceholder = "{configuration}";
    private const string JobPlaceholder = "{job}";

    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list build configurations",
                "GET",
                "/api/v1/source-build-configurations",
                SourceBuildsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "list build jobs",
                "GET",
                "/api/v1/source-build-jobs",
                SourceBuildsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read build job",
                "GET",
                $"/api/v1/source-build-jobs/{JobPlaceholder}",
                SourceBuildsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read build logs",
                "GET",
                $"/api/v1/source-build-jobs/{JobPlaceholder}/logs?webServiceId={WebServicePlaceholder}",
                SourceBuildsPermissions.LogsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "create build configuration",
                "POST",
                "/api/v1/source-build-configurations",
                SourceBuildsPermissions.Write,
                TenantRole.Member,
                new
                {
                    technicalName = "role-matrix-create",
                    sourceRepositoryId = GuardedAction.NewId(),
                    webServiceId = WebServicePlaceholder,
                    recipe = new { dockerfile = "FROM scratch" },
                }),
            new GuardedAction(
                "update build configuration",
                "PUT",
                $"/api/v1/source-build-configurations/{ConfigurationPlaceholder}",
                SourceBuildsPermissions.Write,
                TenantRole.Member,
                new { recipe = new { dockerfile = "FROM busybox" }, expectedRevision = 999 }),
            new GuardedAction(
                "start build",
                "POST",
                $"/api/v1/source-build-configurations/{ConfigurationPlaceholder}/builds",
                SourceBuildsPermissions.Write,
                TenantRole.Member),
            new GuardedAction(
                "delete build configuration",
                "DELETE",
                $"/api/v1/source-build-configurations/{ConfigurationPlaceholder}",
                SourceBuildsPermissions.Delete,
                TenantRole.Member),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    /// <summary>Operations on an existing build are authorized in its stored group, so they need real documents.</summary>
    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, Data.TenantId, "role-matrix", GuardedAction.NewId()));
        var configuration = SourceBuildConfigurationFactory.Create(
            Data.TenantId,
            group.Id,
            "role-matrix",
            ObjectId.GenerateNewId().ToString(),
            service.Id,
            new SourceBuildRecipe("FROM scratch"),
            new ManualSourceBuildConfigurationOrigin(Data.UserId),
            SourceBuildConfigurationFactory.DefaultOptions);
        await Fixture.DbContext.SourceBuildConfigurations.InsertOneAsync(configuration);
        var job = SourceBuildJobFactory.CreateManual(
            Data.TenantId,
            group.Id,
            configuration.Id,
            configuration.SourceRepositoryId,
            service.Id,
            "main",
            "abc123",
            new SourceBuildInputVersion(1, 1, 1),
            configuration.Recipe,
            Data.UserId,
            Data.UserEmail,
            new SourceBuildJobFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.DbContext.SourceBuildJobs.InsertOneAsync(job);
        // The create body names a WebService without a configuration, so an authorized caller is not rejected by
        // the one-configuration-per-service rule before reaching the handler.
        var unconfigured = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, Data.TenantId, "role-matrix-unconfigured", GuardedAction.NewId()));
        var webServiceId = action.Body is null ? service.Id : unconfigured.Id;
        return action with
        {
            Route = action.Route
                .Replace(WebServicePlaceholder, service.Id, StringComparison.Ordinal)
                .Replace(ConfigurationPlaceholder, configuration.Id, StringComparison.Ordinal)
                .Replace(JobPlaceholder, job.Id, StringComparison.Ordinal),
            Body = action.Body is null
                ? null
                : JsonSerializer.Deserialize<JsonObject>(
                    JsonSerializer.Serialize(action.Body)
                        .Replace(WebServicePlaceholder, webServiceId, StringComparison.Ordinal)),
        };
    }
}
