// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.PrivateAccess.Application.Grants;
using Pole.Features.Tenants.Events;

namespace Pole.Features.PrivateAccess.Application.Consumers;

public sealed class RevokeGrantsOnMembershipEndedConsumer(
    RevokeGrantsOfEndedMembership revokeGrants
) : IConsumer<TenantMembershipEndedEvent>
{
    public Task Consume(ConsumeContext<TenantMembershipEndedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(TenantMembershipEndedEvent message, CancellationToken cancellationToken = default) =>
        revokeGrants(
            new RevokeGrantsOfEndedMembershipRequest(
                message.EventCore.TenantId,
                message.UserId,
                message.EventCore.OccurredOn),
            cancellationToken);
}
