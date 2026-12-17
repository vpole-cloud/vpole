// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.SourceBuilds.Events;

/// <summary>A configuration changed. <see cref="ResourceGroupId" /> is the group it stored when it was created.</summary>
[EntityName("pole.source-builds/v1/source-build-configuration-changed")]
public sealed record SourceBuildConfigurationChangedEvent(
    string ConfigurationId,
    string WebServiceId,
    string TechnicalName,
    long Revision,
    string ResourceGroupId
) : IPoleEvent
{
    public EventCore EventCore { get; init; } = EventCore.Create();
}
