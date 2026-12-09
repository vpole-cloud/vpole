// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;

namespace Pole.ASP.Helpers;

/// <summary>The audit actions an endpoint can record. Each must be registered by its owning feature.</summary>
public sealed record AuditActionsMetadata(
    IReadOnlyList<string> ActionIds
);

/// <summary>Why an endpoint that would otherwise need audit metadata records nothing.</summary>
public sealed record AuditExemptionMetadata(
    string Reason
);

/// <summary>
///     Declares audit coverage. Every POST, PUT, PATCH and DELETE endpoint, and every GET endpoint that
///     returns a credential or changes state, declares either its actions or an exemption with a reason.
/// </summary>
public static class AuditEndpointConventionExtensions
{
    public static TBuilder WithAuditActions<TBuilder>(this TBuilder builder, params string[] actionIds)
        where TBuilder : IEndpointConventionBuilder
    {
        if (actionIds.Length == 0 || actionIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("An endpoint must declare at least one audit action ID.", nameof(actionIds));

        return builder.WithMetadata(new AuditActionsMetadata(actionIds.Distinct(StringComparer.Ordinal).ToArray()));
    }

    public static TBuilder WithoutAudit<TBuilder>(this TBuilder builder, string reason)
        where TBuilder : IEndpointConventionBuilder
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("An audit exemption requires a reason.", nameof(reason));

        return builder.WithMetadata(new AuditExemptionMetadata(reason));
    }
}
