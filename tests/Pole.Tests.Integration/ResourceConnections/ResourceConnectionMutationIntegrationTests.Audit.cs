// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

public sealed partial class ResourceConnectionMutationIntegrationTests
{
    [Fact]
    public async Task Connection_creation_and_deletion_request_are_recorded_on_both_resource_timelines()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("connection-audit"));
        var source = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "caller"))).AssertSuccess();
        var destination = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "receiver"))).AssertSuccess();
        var create = new CreateResourceConnectionRequest(
            new CreateResourceConnectionBody(
                "audited-link",
                WebServiceResourceDeployment.ResourceType.Value,
                source.WebServiceId,
                WebServiceResourceDeployment.ResourceType.Value,
                destination.WebServiceId,
                "http"),
            Data.TenantId,
            Data.User);
        var created = Assert.IsType<CreateResourceConnectionResponse>(
            (await Mediator.Send(create)).AssertHandlerOutcome().Value);
        Assert.IsType<ConnectionNameAlreadyExists>((await Mediator.Send(create)).AssertHandlerOutcome().Value);
        Services.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        var delete = new DeleteResourceConnectionRequest(created.Id, Data.TenantId, Data.User);
        Assert.IsType<DeleteResourceConnectionResponse>((await Mediator.Send(delete)).AssertHandlerOutcome().Value);
        Assert.IsType<DeleteResourceConnectionResponse>((await Mediator.Send(delete)).AssertHandlerOutcome().Value);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, created.Id);
        Assert.Equal(
            ["pole/resource-connection.created", "pole/resource-connection.deletion-requested"],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
                Assert.Equal(
                    [
                        new AuditSubjectRecord("pole/web-service", source.WebServiceId, "caller", group.Id, null),
                        new AuditSubjectRecord("pole/web-service", destination.WebServiceId, "receiver", group.Id, null),
                        new AuditSubjectRecord("pole/resource-connection", created.Id, "audited-link", group.Id, null),
                    ],
                    record.Subjects);
                Assert.Empty(record.Changes);
            });
        Assert.Equal(
            2,
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, destination.WebServiceId))
            .Count(record => record.ActionId.StartsWith("pole/resource-connection.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_connection_deleted_with_its_resource_records_nothing()
    {
        var connection = await CreateWebConnectionAsync();

        _ = (await Mediator.Send(
                new DeleteWebServiceRequest(connection.DestinationResourceId, Data.TenantId, Data.User)))
            .AssertSuccess();

        Assert.Equal(
            ["pole/resource-connection.created"],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, connection.Id))
            .Select(record => record.ActionId));
    }
}
