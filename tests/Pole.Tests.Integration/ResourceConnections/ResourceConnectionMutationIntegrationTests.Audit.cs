// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Commands;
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
        var create = new CreateResourceConnection(
            Data.TenantId,
            "audited-link",
            new ResourceReference("WebService", "caller"),
            new ResourceReference("WebService", "receiver"),
            "http");
        var created = Assert.IsType<ResourceConnectionSaved>((await Services.SendAsUserAsync(Data, create)).Value);
        Assert.IsType<ConnectionNameAlreadyExists>(
            Assert.IsType<ResourceConnectionCommandError>((await Services.SendAsUserAsync(Data, create)).Value).Value);
        var delete = new DeleteResourceConnection(Data.TenantId, "audited-link");
        Assert.IsType<ResourceConnectionSaved>((await Services.SendAsUserAsync(Data, delete)).Value);
        Assert.IsType<ResourceConnectionSaved>((await Services.SendAsUserAsync(Data, delete)).Value);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, created.ConnectionId);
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
                        new AuditSubjectRecord(
                            "pole/web-service",
                            destination.WebServiceId,
                            "receiver",
                            group.Id,
                            null),
                        new AuditSubjectRecord(
                            "pole/resource-connection",
                            created.ConnectionId,
                            "audited-link",
                            group.Id,
                            null),
                    ],
                    record.Subjects);
                Assert.Empty(record.Changes);
            });
        Assert.Equal(
            2,
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, destination.WebServiceId)).Count(record =>
                record.ActionId.StartsWith("pole/resource-connection.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_connection_deleted_with_its_resource_records_nothing()
    {
        var connection = await CreateWebConnectionAsync();

        _ = (await Mediator.Send(
            new DeleteWebServiceRequest(connection.DestinationResourceId, Data.TenantId, Data.User))).AssertSuccess();

        Assert.Equal(
            ["pole/resource-connection.created"],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, connection.Id))
            .Select(record => record.ActionId));
    }
}
