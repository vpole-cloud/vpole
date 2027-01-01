// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.GitOps.Domain;

/// <param name="Planned">
///     True when the target did not exist at the approval, so its ID was only reserved. If the plan stops before it creates the
///     target, a later plan reserves another ID and can replace this reference.
/// </param>
public sealed record GitAcceptedReference(
    [property: BsonId] string Id,
    GitSourceIdentity Source,
    string ConsumerResourceId,
    GitResourceIdentity Target,
    [property: BsonDefaultValue(null)] bool? Planned
);
