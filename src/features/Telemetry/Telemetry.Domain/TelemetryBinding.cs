// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Telemetry.Domain;

/// <summary>
///     The one telemetry choice of a registered resource. It lives in the group of that resource; its destination may
///     be in another group. <see cref="DeclarationName" /> is the name in the manifest that created the binding; a
///     binding made through the API has none.
/// </summary>
public sealed record TelemetryBinding(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string TenantId,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string ResourceGroupId,
    string ResourceType,
    string ResourceId,
    TelemetryDelivery Delivery,
    string? DeclarationName,
    long Revision,
    TelemetryTimestamps Timestamps
) : IResourceGroupOwned
{
    /// <summary>The same instance when the delivery is equal, so a repeated request changes nothing.</summary>
    public TelemetryBinding ChangeDelivery(TelemetryDelivery delivery, DateTime changedAtUtc) => Delivery == delivery
        ? this
        : this with
        {
            Delivery = delivery,
            Revision = checked(Revision + 1),
            Timestamps = Timestamps.ChangedAt(changedAtUtc),
        };
}

/// <summary>The destination of every resource in a group that has no binding of its own.</summary>
public sealed record TelemetryGroupDefault(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string TenantId,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string ResourceGroupId,
    DestinationDelivery Delivery,
    long Revision,
    TelemetryTimestamps Timestamps
) : IResourceGroupOwned
{
    /// <summary>The same instance when the delivery is equal, so a repeated request changes nothing.</summary>
    public TelemetryGroupDefault ChangeDelivery(DestinationDelivery delivery, DateTime changedAtUtc) =>
        Delivery == delivery
            ? this
            : this with
            {
                Delivery = delivery,
                Revision = checked(Revision + 1),
                Timestamps = Timestamps.ChangedAt(changedAtUtc),
            };
}

public static class TelemetryBindingFactory
{
    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc
    );

    /// <summary>The bound resource, with the group it is registered in.</summary>
    public sealed record Resource(
        string TenantId,
        string ResourceGroupId,
        string ResourceType,
        string ResourceId
    );

    /// <summary><paramref name="declarationName" /> is null for a binding made through the API.</summary>
    public static TelemetryBinding Create(
        Resource resource,
        TelemetryDelivery delivery,
        string? declarationName,
        CreateOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.ResourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.ResourceId);
        return new TelemetryBinding(
            ObjectId.Parse(options.Id).ToString(),
            ObjectId.Parse(resource.TenantId).ToString(),
            ObjectId.Parse(resource.ResourceGroupId).ToString(),
            resource.ResourceType,
            resource.ResourceId,
            delivery,
            declarationName,
            1,
            TelemetryTimestamps.CreatedAt(options.CreatedAtUtc));
    }

    public static TelemetryGroupDefault CreateGroupDefault(
        string tenantId,
        string resourceGroupId,
        DestinationDelivery delivery,
        CreateOptions options) => new(
        ObjectId.Parse(options.Id).ToString(),
        ObjectId.Parse(tenantId).ToString(),
        ObjectId.Parse(resourceGroupId).ToString(),
        delivery,
        1,
        TelemetryTimestamps.CreatedAt(options.CreatedAtUtc));
}
