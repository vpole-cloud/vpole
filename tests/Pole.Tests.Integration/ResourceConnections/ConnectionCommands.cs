// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

/// <summary>Sends connection commands as the signed-in owner of the test tenant, each in a scope like a request's.</summary>
internal static class ConnectionCommands
{
    public static async Task<ResourceConnection> ConnectAsync(
        this IServiceProvider services,
        IntegrationTestData data,
        string name,
        ResourceReference source,
        ResourceReference destination,
        string endpoint)
    {
        var saved = Assert.IsType<ResourceConnectionSaved>(
            (await services.SendAsUserAsync(
                data,
                new CreateResourceConnection(data.TenantId, name, source, destination, endpoint))).Value);
        return await services.GetRequiredService<IMongoCollection<ResourceConnection>>()
            .Find(connection => connection.Id == saved.ConnectionId)
            .SingleAsync();
    }

    public static async Task<ResourceConnectionCommandOutcome> SendAsUserAsync(
        this IServiceProvider services,
        IntegrationTestData data,
        IMediatorRequest<ResourceConnectionCommandOutcome> command)
    {
        await using var request = services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(data.User.UserId, data.User.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            data.TenantId,
            "Test tenant",
            TenantRole.Owner,
            ResourceGroupRoles.None);
        return (await request.ServiceProvider.GetRequiredService<IMediator>().Send(command)).AssertHandlerOutcome();
    }
}
