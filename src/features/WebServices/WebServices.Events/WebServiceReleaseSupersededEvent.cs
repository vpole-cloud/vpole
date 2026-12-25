// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.WebServices.Events;

/// <summary>
///     A newer release replaced a pending one, so no deployment completes the older release anymore. A release ends
///     with either this event or <see cref="WebServiceDeploymentCompletedEvent" />, never with both.
/// </summary>
[EntityName("pole.web-services/v1/web-service-release-superseded")]
public sealed record WebServiceReleaseSupersededEvent(
    string ReleaseId,
    string WebServiceId,
    string SupersededByReleaseId,
    EventCore EventCore
) : IPoleEvent;
