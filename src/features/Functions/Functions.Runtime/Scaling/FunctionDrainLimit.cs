// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Gateway;

namespace Pole.Features.Functions.Runtime.Scaling;

/// <summary>
///     How long the pods of a replaced revision may say that they still have work. No HTTP request to the revision
///     can still be within its deadline afterwards, so only requests before their start and timer runs, which Pole
///     knows itself, keep the revision.
/// </summary>
public static class FunctionDrainLimit
{
    /// <summary>For the calls between the steps of a request that have their own deadlines.</summary>
    private static readonly TimeSpan Reserve = TimeSpan.FromSeconds(30);

    public static TimeSpan For(FunctionRevision revision, FunctionGatewayOptions gateway) => TimeSpan.FromSeconds(
        gateway.RequestBodyTimeoutSeconds + revision.Spec.Scaling.ActivationTimeoutSeconds +
        gateway.ExecutionTimeoutSeconds) + Reserve;

    public static bool IsReached(
        FunctionRevision revision,
        FunctionGatewayOptions gateway,
        DateTimeOffset now) => revision.Status is DrainingFunctionRevisionStatus draining &&
        (draining.DrainingSinceUtc is not { } since || now - since >= For(revision, gateway));
}
