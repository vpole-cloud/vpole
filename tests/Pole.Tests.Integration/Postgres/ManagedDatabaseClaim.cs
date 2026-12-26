// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.Postgres;

internal static class ManagedDatabaseClaim
{
    /// <summary>
    ///     Commits a claim on the cluster for a consumer that has a registration and a placement but no document, so
    ///     GitOps cannot name it. Returns the ID of the consumer.
    /// </summary>
    public static async Task<string> CreateAsync(
        IServiceProvider services,
        TestDatabaseScope fixture,
        IntegrationTestData data,
        string clusterId)
    {
        var context = fixture.DbContext;
        var group = await context.InsertResourceGroupAsync(data.SeedResourceGroup("consumer"));
        var type = ResourceTypeId.Create("pole/web-service");
        var id = ObjectId.GenerateNewId().ToString();
        using var session = await fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<RegisteredResource>(
            (await services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        group.TenantId,
                        group.Id,
                        new ResourceRegistrationDescriptor(type, id, "consumer")),
                    session)).Value);
        await context.ResourceDeployments.InsertOneAsync(
            session,
            ResourceDeploymentFactory.Create(
                group.TenantId,
                type,
                id,
                group.Id,
                group.DefaultIsolationScopeId,
                ResolvedResourcePlacement.Create(
                    ObjectId.GenerateNewId().ToString(),
                    TestData.DefaultDeploymentTargetId,
                    $"managed-{group.Id}",
                    1,
                    1,
                    ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
                    null,
                    ResourceDeploymentTestData.Compute(),
                    DateTime.UtcNow),
                ResourcePlacementCapability.SingleTarget,
                true,
                ResourceDeploymentFactory.DefaultOptions));
        Assert.IsType<PostgresManagedDatabaseReference>(
            (await services.GetRequiredService<ClaimPostgresManagedDatabase>()(
                new ClaimPostgresManagedDatabaseRequest(
                    group.TenantId,
                    clusterId,
                    new PostgresManagedDatabaseOwner(type.Value, id),
                    new PostgresManagedDatabasePlacement(
                        group.Id,
                        group.DefaultIsolationScopeId,
                        TestData.DefaultDeploymentTargetId),
                    "app"),
                session,
                default)).Value);
        await session.CommitTransactionAsync();
        return id;
    }
}
