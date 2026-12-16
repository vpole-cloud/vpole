// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Postgres.Contracts;

/// <summary>
///     The resource type of a PostgreSQL cluster. Another feature names it to target a cluster in a multi-resource
///     operation, such as a SeaweedFS instance that claims its metadata database on an existing cluster.
/// </summary>
public static class PostgresResourceType
{
    public static ResourceTypeId Id { get; } = ResourceTypeId.Create("pole/postgresql");
}
