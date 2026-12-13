// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Audit.Domain;

/// <summary>
///     An append-only record of a platform operation that vPole accepted, such as a deployment-target or
///     compute-profile change. It belongs to no tenant and only platform administrators read it. It is written
///     in the transaction of the change it describes and is never updated or deleted by vPole; the TTL index
///     removes it after <see cref="ExpiresAtUtc" />.
/// </summary>
public sealed record PlatformAuditRecord(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string ActionId,
    DateTime OccurredAtUtc,
    DateTime ExpiresAtUtc,
    string TraceId,
    string CorrelationId,
    ImmutableList<AuditSubjectRecord> Subjects,
    AuditActorRecord Actor,
    ImmutableList<AuditChangeRecord> Changes,
    [property: BsonIgnoreIfNull]
    AuditRequestContextRecord? RequestContext
);
