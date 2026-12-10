// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Testing;

namespace Pole.Features.Postgres.Tests.Integration.Infrastructure;

public static class PostgresTestSeedExtensions
{
    public static async Task<ResourceGroup> InsertResourceGroupAsync(this PostgresTestStore store, ResourceGroup group)
    {
        await new ResourceGroupTestData(store.Database).SeedAsync(group);
        return group;
    }

    public static Task<long> CountOutboxMessagesAsync(this PostgresTestStore store, string eventType) =>
        store.OutboxMessages.CountDocumentsAsync(message => message.EventType == eventType);

    /// <summary>Completes the placement's current apply with a PostgreSQL endpoint, dated just after its last update.</summary>
    public static async Task MarkAppliedAsync(this PostgresTestStore store, ResourceDeployment deployment, string host)
    {
        var startedAt = deployment.UpdatedAtUtc.AddSeconds(1);
        if (deployment.State is WaitingForRuntimeCellResourceDeploymentState)
        {
            var runtimeCell = await store.RuntimeCells
                .Find(item => item.Id == deployment.RuntimeCellId)
                .SingleAsync();
            var readyCell = runtimeCell.MarkReady(runtimeCell.DesiredGeneration, startedAt);
            await store.RuntimeCells.ReplaceOneAsync(item => item.Id == runtimeCell.Id, readyCell);
            deployment = deployment.MarkRuntimeCellReady(startedAt);
            startedAt = deployment.UpdatedAtUtc.AddSeconds(1);
        }

        var claimId = ObjectId.GenerateNewId().ToString();
        var claimed = deployment.Start(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            claimId,
            startedAt,
            startedAt.AddMinutes(1));
        var applied = claimed.Complete(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            claimId,
            [ResourceDeploymentEndpoint.Create("PostgreSql", host, 5432, "postgresql")],
            startedAt.AddSeconds(1));
        await store.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, applied);
    }
}
