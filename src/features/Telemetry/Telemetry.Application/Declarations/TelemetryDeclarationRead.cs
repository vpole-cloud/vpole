// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>
///     One read of a declaration in a transaction. An operation resolves names to the IDs its run accepted, a preview to
///     the IDs it was given, and a plan without either to the current resources.
/// </summary>
internal sealed record TelemetryDeclarationRead(
    string TenantId,
    CompiledDeclaration Declaration,
    GitOperationInput? Operation,
    IReadOnlyList<GitPreviewResolvedReference>? Preview,
    IClientSessionHandle Session
);

internal sealed class TelemetryDeclarationReferences(
    IGitOpsMutations git
)
{
    public Task<string?> ResolveAsync(
        TelemetryDeclarationRead read,
        ResourceAddress address,
        CancellationToken ct)
    {
        if (read.Preview is not null)
            return Task.FromResult(read.Preview.SingleOrDefault(item => item.Address == address)?.ResourceId);
        return read.Operation is { } operation
            ? git.ResolveAcceptedAsync(
                new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, address),
                read.Session,
                ct)
            : git.ResolveAsync(new ResolveGitResourceRequest(read.TenantId, address), read.Session, ct);
    }
}
