// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Telemetry.Domain;

/// <summary>
///     Where telemetry of a tenant's services can be sent. Its name, group and isolation scope never change; its
///     settings do, and each change advances <see cref="Revision" />. <see cref="ReferenceFence" /> is for writers that
///     start to use the destination: they advance it, so they cannot pass its deletion.
/// </summary>
public sealed record TelemetryDestination(
    [property: BsonId, BsonRepresentation(BsonType.ObjectId)]
    string Id,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string TenantId,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string ResourceGroupId,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string IsolationScopeId,
    string Name,
    TelemetryDestinationSettings Settings,
    long Revision,
    long ReferenceFence,
    TelemetryDestinationTimestamps Timestamps
) : IResourceGroupOwned
{
    /// <summary>The same instance when the settings are equal, so a repeated request changes nothing.</summary>
    public TelemetryDestination ChangeSettings(TelemetryDestinationSettings settings, DateTime changedAtUtc)
    {
        if (Settings == settings)
            return this;
        if (changedAtUtc.Kind != DateTimeKind.Utc || changedAtUtc < Timestamps.CreatedAtUtc)
            throw new ArgumentException("Change time must be UTC and follow creation.", nameof(changedAtUtc));

        return this with
        {
            Settings = settings,
            Revision = checked(Revision + 1),
            Timestamps = Timestamps with { UpdatedAtUtc = changedAtUtc },
        };
    }
}

public sealed record TelemetryDestinationTimestamps(
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

public static class TelemetryDestinationFactory
{
    public const int MaximumNameLength = 63;

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc
    );

    /// <summary>The group and isolation scope that own a new destination.</summary>
    public sealed record Placement(
        string TenantId,
        string ResourceGroupId,
        string IsolationScopeId
    );

    public static TelemetryDestination Create(
        Placement placement,
        string name,
        TelemetryDestinationSettings settings,
        CreateOptions options)
    {
        if (!IsValidName(name))
            throw new ArgumentException("Use a lowercase resource name of at most 63 characters.", nameof(name));
        if (options.CreatedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Creation time must be UTC.", nameof(options));

        return new TelemetryDestination(
            ObjectId.Parse(options.Id).ToString(),
            ObjectId.Parse(placement.TenantId).ToString(),
            ObjectId.Parse(placement.ResourceGroupId).ToString(),
            ObjectId.Parse(placement.IsolationScopeId).ToString(),
            name,
            settings,
            1,
            0,
            new TelemetryDestinationTimestamps(options.CreatedAtUtc, options.CreatedAtUtc));
    }

    /// <summary>A DNS label that starts with a letter, as manifests name resources.</summary>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaximumNameLength } && char.IsAsciiLetterLower(name[0]) && name[^1] != '-' &&
        name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');
}
