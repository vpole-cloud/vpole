// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;

[CollectionDefinition(Name)]
public sealed class SeaweedFSCollection : ICollectionFixture<SeaweedFSHostFixture>
{
    public const string Name = "seaweedfs-mongo";
}

/// <summary>
/// One Mongo container with two lazily started hosts, each owning a database that is migrated once. Cases in this
/// collection run serially, own a tenant and never reset a database.
/// </summary>
public sealed class SeaweedFSHostFixture : MongoReplicaSetFixture
{
    private SeaweedFSTestHost? _api;
    private SeaweedFSTestHost? _retention;

    /// <summary>Shared by every case whose behavior stays inside its tenant.</summary>
    public async Task<SeaweedFSTestHost> ApiAsync() =>
        _api ??= await SeaweedFSTestHost.StartAsync(Client, "pole-seaweedfs-api");

    /// <summary>
    /// The retention job scans every tenant. Its cases share a separate host so it never processes API case data.
    /// </summary>
    public async Task<SeaweedFSTestHost> RetentionAsync() =>
        _retention ??= await SeaweedFSTestHost.StartAsync(Client, "pole-seaweedfs-retention");

    public override Task ResetDatabaseAsync() => throw new NotSupportedException(
        "SeaweedFS cases share migrated databases. Use the case tenant instead of resetting shared storage.");

    public override async Task DisposeAsync()
    {
        try
        {
            if (_api is not null)
                await _api.DisposeAsync();
        }
        finally
        {
            try
            {
                if (_retention is not null)
                    await _retention.DisposeAsync();
            }
            finally
            {
                await base.DisposeAsync();
            }
        }
    }
}
