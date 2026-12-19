// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Tenants.Application.Members;

namespace Pole.Features.Tenants.Application.Consumers;

public sealed class RemoveRolesOnResourceGroupDeletedConsumer(
    RemoveResourceGroupRoles removeRoles
) : IConsumer<ResourceGroupDeletedEvent>
{
    public Task Consume(ConsumeContext<ResourceGroupDeletedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(ResourceGroupDeletedEvent message, CancellationToken cancellationToken = default) => removeRoles(
        new RemoveResourceGroupRolesRequest(message.EventCore.TenantId, message.ResourceGroupId, message.Name),
        cancellationToken);
}
