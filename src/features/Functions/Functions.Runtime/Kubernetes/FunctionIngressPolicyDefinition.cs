// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;

namespace Pole.Features.Functions.Runtime.Kubernetes;

internal static class FunctionIngressPolicyDefinition
{
    public const string Purpose = "function-gateway";

    public static ResourceIngressPolicyDefinition Gateway { get; } = new(
        FunctionResourceDeployment.ResourceType,
        Purpose,
        RequiresIngressPlacement: false,
        ports => ports.SequenceEqual([NetworkPort.Create(FunctionRevisionInKubernetes.AgentPort)]),
        request => ImmutableDictionary<string, string>.Empty
            .Add(PoleMetadataKeys.TenantId, request.TenantId)
            .Add(PoleMetadataKeys.RuntimeCellId, request.RuntimeCellId)
            .Add(PoleMetadataKeys.ResourceDeploymentId, request.ResourceDeploymentId),
        (_, sources) => sources.Get(FunctionResourceDeployment.GatewaySourceName));
}
