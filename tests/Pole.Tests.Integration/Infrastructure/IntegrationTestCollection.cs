// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
/// The classes of a tenant collection share its database. Any other class with MongoDB is an
/// <see cref="IIsolatedIntegrationTest" />, and only one that changes the state of the process names a collection.
/// </summary>
public static class IntegrationTestCollection
{
    /// <summary>Runs alone, after all other collections, because it changes the environment of the process.</summary>
    public const string Exclusive = "integration-process-state";

    /// <summary>These classes replace Hangfire's log provider, which the whole process shares.</summary>
    public const string HangfireLogging = "integration-hangfire-logging";

    public const string Tenant1 = "integration-tenant-1";
    public const string Tenant2 = "integration-tenant-2";
    public const string Tenant3 = "integration-tenant-3";
    public const string Tenant4 = "integration-tenant-4";

    public static bool IsTenant(string? name) => name is Tenant1 or Tenant2 or Tenant3 or Tenant4;
}

[CollectionDefinition(IntegrationTestCollection.Exclusive, DisableParallelization = true)]
public sealed class ProcessStateCollection;

[CollectionDefinition(IntegrationTestCollection.HangfireLogging)]
public sealed class HangfireLoggingCollection;

[CollectionDefinition(IntegrationTestCollection.Tenant1)]
public sealed class TenantOneCollection : ICollectionFixture<MongoReplicaSetFixture>;

[CollectionDefinition(IntegrationTestCollection.Tenant2)]
public sealed class TenantTwoCollection : ICollectionFixture<MongoReplicaSetFixture>;

[CollectionDefinition(IntegrationTestCollection.Tenant3)]
public sealed class TenantThreeCollection : ICollectionFixture<MongoReplicaSetFixture>;

[CollectionDefinition(IntegrationTestCollection.Tenant4)]
public sealed class TenantFourCollection : ICollectionFixture<MongoReplicaSetFixture>;
