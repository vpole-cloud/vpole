// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.Users.Events;

/// <summary>The user needs the email that lets them set a password and verify their address.</summary>
[EntityName("pole.users/v1/account-setup-requested")]
public sealed record AccountSetupRequestedEvent(
    string UserId,
    EventCore EventCore
) : IPoleEvent;
