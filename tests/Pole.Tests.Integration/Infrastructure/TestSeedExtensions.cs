// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.WebServices.Domain;

namespace Pole.Tests.Integration.Infrastructure;

public static class TestSeedExtensions
{
    public static async Task<ResourceGroup> InsertResourceGroupAsync(
        this MongoTestStore dbContext,
        ResourceGroup resourceGroup)
    {
        await new ResourceGroupTestData(dbContext.Database).SeedAsync(resourceGroup);

        return resourceGroup;
    }

    public static async Task<WebService> InsertWebServiceAsync(this MongoTestStore dbContext, WebService webService)
    {
        await dbContext.Database.WebServices().InsertOneAsync(webService);
        return webService;
    }

    /// <summary>
    ///     Lifts the rule of one cluster in a database that only one test uses. An installation never has two targets,
    ///     but profile mappings, references and clients are still keyed by target ID. Use this only to test those keys.
    /// </summary>
    public static Task AllowSeveralDeploymentTargetsAsync(this MongoTestStore dbContext) =>
        dbContext.DeploymentTargets.Indexes.DropOneAsync(DeploymentTargetIndexes.OnlyTarget);

    /// <summary>Leaves an installation without a cluster, so that a test can connect one through the API.</summary>
    public static async Task RemoveDeploymentTargetAsync(this MongoTestStore dbContext)
    {
        await dbContext.DeploymentTargetSettings.DeleteManyAsync(FilterDefinition<DeploymentTargetSettings>.Empty);
        await dbContext.DeploymentTargets.DeleteManyAsync(FilterDefinition<DeploymentTarget>.Empty);
    }

    public static async Task<long> CountOutboxMessagesAsync(
        this MongoTestStore dbContext,
        string? tenantId,
        string eventType)
    {
        return await dbContext.OutboxMessages.CountDocumentsAsync(message =>
            message.TenantId == tenantId && message.EventType == eventType);
    }

    public static Task<long> CountAllOutboxMessagesAsync(this MongoTestStore dbContext, string eventType) =>
        dbContext.OutboxMessages.CountDocumentsAsync(message => message.EventType == eventType);
}
