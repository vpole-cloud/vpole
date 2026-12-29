// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.WebServices.Application.Common;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>The limits of autoscaling, for commands and manifests alike.</summary>
internal static class WebServiceAutoscalingRules
{
    public const int MaximumReplicas = 1000;

    public const string Message
        = "Use 1 to 1000 replicas, a maximum that is not below the minimum, and a cpu or memory target of at least 1 percent.";

    public static bool IsValid(AutoscalingSpecDto? value) => value is
        {
            MinReplicas: >= 1, MaxReplicas: <= MaximumReplicas,
            Metric: { Type: "cpu" or "memory", TargetAverageUtilization: >= 1 },
        } && value.MaxReplicas >= value.MinReplicas;
}
