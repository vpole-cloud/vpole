// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Common;

internal static class WebServicePublicIngressPort
{
    /// <summary>The first port is the one that a public service answers on.</summary>
    public static bool Exists(WebServiceConfig config) => config.PortMappings.FirstOrDefault() is { } port &&
        TryResolve(port.Protocol, port.TargetPort, out _);

    public static bool TryResolve(
        string? protocol,
        string? targetPort,
        out NetworkPort port)
    {
        port = default;
        return string.Equals(protocol, "TCP", StringComparison.OrdinalIgnoreCase) &&
            NetworkPort.TryParse(targetPort, out port);
    }
}
