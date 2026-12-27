// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Secrets.Domain;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application;

internal static class SecretIdentity
{
    // Public routes validate IDs first. Trusted cleanup events can contain non-ObjectId
    // provider IDs; retain those as nonmatching identities rather than failing delivery.
    internal static string ObjectId(string value) =>
        MongoDB.Bson.ObjectId.TryParse(value, out var id) ? id.ToString() : value;
}
