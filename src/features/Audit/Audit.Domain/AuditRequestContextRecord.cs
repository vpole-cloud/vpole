// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Audit.Domain;

/// <summary>
///     Where the request that made a change came from: the client address after trusted-proxy processing, its user
///     agent, for a signed-in user the identity provider's session, and what the operator's IP databases know about
///     a public client address. Present only on records of user and credential actors written during an HTTP
///     request, and only while request context recording is enabled.
///     These are personal data: tenant Admins and Owners and platform administrators read them.
/// </summary>
public sealed record AuditRequestContextRecord(
    [property: BsonIgnoreIfNull]
    string? ClientAddress,
    [property: BsonIgnoreIfNull]
    string? UserAgent,
    [property: BsonIgnoreIfNull]
    string? SessionId,
    [property: BsonIgnoreIfNull]
    AuditNetworkRecord? Network
);
