// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Contracts;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Telemetry.Tests.Integration;

public sealed class BindableTelemetryResourcesTests
{
    [Fact]
    public void Repeated_registrations_are_rejected()
    {
        var first = TestTelemetryService.Resource;
        var other = ResourceTypeId.Create(TestTelemetryService.Unbindable);
        _ = new BindableTelemetryResources([first, first with { ResourceType = other, DeclarationKind = "Other" }]);

        AssertRejected(
            first with { DeclarationKind = "Other" },
            $"telemetry resource type '{first.ResourceType.Value}'");
        AssertRejected(first with { ResourceType = other }, "telemetry declaration kind 'TestService'");
    }

    private static void AssertRejected(BindableTelemetryResource second, string expected) => Assert.Contains(
        expected,
        Assert.Throws<InvalidOperationException>(() =>
                new BindableTelemetryResources([TestTelemetryService.Resource, second]))
            .Message,
        StringComparison.Ordinal);
}
