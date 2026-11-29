// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Outbox.Domain;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSPersistenceTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    [Fact]
    public async Task Create_and_event_commit_together_and_abort_together()
    {
        using var scope = Case.Host.Services.CreateScope();
        var persist = scope.ServiceProvider.GetRequiredService<PersistCreatedSeaweedFS>();
        var load = scope.ServiceProvider.GetRequiredService<LoadSeaweedFSById>();
        var tenant = Case.TenantId;

        SeaweedFSService Create(string name) => SeaweedFSFactory.Create(
            tenant,
            name,
            ObjectId.GenerateNewId().ToString(),
            new(
                SeaweedFSMode.SingleNode,
                new(10, ObjectId.GenerateNewId().ToString()),
                new EmbeddedSeaweedFSMetadata()),
            ImmutableHashSet<string>.Empty,
            ObjectId.GenerateNewId().ToString(),
            new(100, 128, 4, 12));

        var committed = Create("committed");
        using (var session = await Case.Host.Database.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<SeaweedFSServicePersisted>((await persist(session, committed)).Value);
            await session.CommitTransactionAsync();
        }

        var aborted = Create("aborted");
        using (var session = await Case.Host.Database.Client.StartSessionAsync())
        {
            session.StartTransaction();
            await persist(session, aborted);
            await session.AbortTransactionAsync();
        }

        Assert.NotNull(await load(tenant, committed.Id));
        Assert.Null(await load(tenant, aborted.Id));
        Assert.Null(await load(ObjectId.GenerateNewId().ToString(), committed.Id));
        var messages = await Case.Collection<OutboxMessage>("OutboxMessages")
            .Find(message => message.TenantId == tenant)
            .ToListAsync();
        Assert.Equal(tenant, Assert.Single(messages).TenantId);
        Assert.Equal("pole.seaweedfs/v1/seaweedfs-service-created", messages[0].EventType);
    }
}
