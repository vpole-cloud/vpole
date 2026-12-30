// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Queries;

/// <summary>What a read shows beside the stored IDs. A name is missing when the caller may not read it.</summary>
public sealed record WebServiceReferenceNames(
    IReadOnlyDictionary<string, string> Connections,
    IReadOnlyDictionary<string, string> Secrets
);

/// <summary>Loads the names that some specifications of one tenant refer to with one query for each kind.</summary>
public sealed class LoadWebServiceReferenceNames(
    LoadReadableConnectionNames loadConnectionNames,
    LoadSecretNames loadSecretNames
)
{
    public async Task<WebServiceReferenceNames> LoadAsync(
        string tenantId,
        IReadOnlyCollection<WebServiceSpec> specs,
        CancellationToken cancellationToken) => new(
        await loadConnectionNames(
            tenantId,
            specs.SelectMany(spec => spec.Config.ConnectionEnvironmentReferences.Values)
                .Select(reference => reference.ConnectionId)
                .ToHashSet(StringComparer.Ordinal),
            cancellationToken),
        await loadSecretNames(
            tenantId,
            specs.SelectMany(spec => spec.Config.SecretEnvironmentReferences.Values)
                .Select(reference => reference.SecretId)
                .ToHashSet(StringComparer.Ordinal),
            cancellationToken));
}
