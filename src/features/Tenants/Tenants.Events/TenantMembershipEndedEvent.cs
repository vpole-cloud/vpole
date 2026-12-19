// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.Tenants.Events;

/// <summary>
///     The user left the tenant, at the event's time. Whatever was issued to that membership before then ends, also
///     when the user has joined again since.
/// </summary>
[EntityName("pole.tenants/v1/membership-ended")]
public sealed record TenantMembershipEndedEvent(
    string UserId,
    EventCore EventCore
) : IPoleEvent;
