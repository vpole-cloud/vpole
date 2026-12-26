// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Contracts;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>
///     The existing PostgreSQL cluster that a command names for the filer metadata. The claim adds a database and a login
///     to that cluster, so the caller needs its write permission.
/// </summary>
internal static class MetadataPostgresTarget
{
    public static IEnumerable<ResourceTarget> Of(string? name) => name is null ? [] : [Named(name)];

    /// <summary>
    ///     The ID that was authorized for the name: for a user by role, for Git by its accepted plan. The cluster is never
    ///     looked up by name again, because the name can belong to another cluster by now.
    /// </summary>
    public static MetadataPostgresOutcome Resolve(
        this AuthorizedNames authorizedNames,
        ITenantMultiResourceOperation command,
        MetadataPostgresReference reference,
        Actor actor)
    {
        if (reference.Name is not { } name)
            return new NoMetadataPostgres();
        return (authorizedNames.TargetIdOf(command, Named(name), actor) ?? reference.AcceptedId) is { } id
            ? new AuthorizedMetadataPostgres(id)
            : new SeaweedFSReferenceUnavailable(SeaweedFSReference.MetadataPostgres, name);
    }

    private static ResourceTarget Named(string name) => ResourceTarget.KnownByName(
        PostgresResourceType.Id.Value,
        name,
        ResourceAccess.Write);
}

internal sealed record MetadataPostgresReference(
    string? Name,
    string? AcceptedId = null
);

internal sealed record NoMetadataPostgres;

internal sealed record AuthorizedMetadataPostgres(
    string Id
);

internal union MetadataPostgresOutcome(
    NoMetadataPostgres,
    AuthorizedMetadataPostgres,
    SeaweedFSReferenceUnavailable);
