// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Search.Contracts;
using Pole.Features.WebServices.Events;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Search;

public static class WebServiceSearchProjection
{
    public static SearchSourceType SourceType { get; }
        = new(ResourceTypeId.Create("pole/web-service"), "WebService", 1, WebServicesPermissions.Read);

    public static SearchProjectionSnapshot Snapshot(
        string tenantId,
        string webServiceId,
        string name,
        string resourceGroupId,
        IEnumerable<string> hostnames,
        string? image,
        long resourceRevision) => new(
        new SearchProjectionIdentity(tenantId, SourceType.ResourceTypeId, webServiceId),
        name,
        resourceGroupId,
        null,
        new[]
            {
                new SearchProjectionField(SearchProjectionFieldType.SourceId, webServiceId),
                new SearchProjectionField(SearchProjectionFieldType.Name, name),
            }.Concat(
                image is null
                    ? []
                    : new[]
                    {
                        new SearchProjectionField(SearchProjectionFieldType.Image, image),
                    })
            .Concat(
                hostnames.Distinct()
                    .Select(hostname => new SearchProjectionField(SearchProjectionFieldType.Domain, hostname)))
            .ToArray(),
        resourceRevision);
}

public sealed class AddWebServiceToSearchOnWebServiceCreatedConsumer(
    CreateSearchProjection createSearchProjection
) : IConsumer<WebServiceCreatedEvent>
{
    public Task Consume(ConsumeContext<WebServiceCreatedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(WebServiceCreatedEvent message, CancellationToken cancellationToken) =>
        createSearchProjection(Snapshot(message), cancellationToken);

    private static SearchProjectionSnapshot Snapshot(WebServiceCreatedEvent message) =>
        WebServiceSearchProjection.Snapshot(
            message.EventCore.TenantId,
            message.WebServiceId,
            message.Name,
            message.ResourceGroupId,
            message.Deployments.SelectMany(deployment => deployment.Hostnames),
            message.Spec.Image.ResolvedImageReference,
            message.ResourceRevision);
}

public sealed class UpdateWebServiceInSearchOnWebServiceUpdatedConsumer(
    UpdateSearchProjection updateSearchProjection
) : IConsumer<WebServiceUpdatedEvent>
{
    public Task Consume(ConsumeContext<WebServiceUpdatedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(WebServiceUpdatedEvent message, CancellationToken cancellationToken) => updateSearchProjection(
        WebServiceSearchProjection.Snapshot(
            message.EventCore.TenantId,
            message.WebServiceId,
            message.Name,
            message.ResourceGroupId,
            message.Deployments.SelectMany(deployment => deployment.Hostnames),
            message.Spec.Image.ResolvedImageReference,
            message.ResourceRevision),
        cancellationToken);
}

public sealed class RemoveWebServiceFromSearchOnWebServiceDeletedConsumer(
    DeleteSearchProjection deleteSearchProjection
) : IConsumer<WebServiceDeletedEvent>
{
    public Task Consume(ConsumeContext<WebServiceDeletedEvent> context) => Handle(
        context.Message.EventCore.TenantId,
        context.Message.WebServiceId,
        context.Message.ResourceRevision,
        context.CancellationToken);

    public Task Handle(
        string tenantId,
        string webServiceId,
        long resourceRevision,
        CancellationToken cancellationToken) => deleteSearchProjection(
        new SearchProjectionIdentity(tenantId, WebServiceSearchProjection.SourceType.ResourceTypeId, webServiceId),
        resourceRevision,
        cancellationToken);
}
