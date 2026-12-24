// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;
using Pole.Encryption;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Secrets.Domain;

/// <summary>
///     The tenant's random key for hashes of configuration values. The ID is the tenant ID, so a tenant has one key. A
///     new key would restart every workload whose pods carry such a hash; wrapping the same key again does not.
/// </summary>
public sealed record ConfigurationHashKey(
    [property: BsonId] string Id,
    string TenantId,
    EncryptedValue Key,
    DateTime CreatedAtUtc
) : ITenantOwned
{
    public override string ToString() => $"ConfigurationHashKey({TenantId})";
}
