// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Audit.Migrations;
using Pole.Testing;
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

[CollectionDefinition(nameof(AuditMongoCollection))]
public sealed class AuditMongoCollection : ICollectionFixture<AuditMongoFixture>;

public sealed class AuditMongoFixture : MongoReplicaSetFixture
{
    public const string ActionId = "pole/test-resource.updated";
    public const string PlatformActionId = "pole/test-target.updated";

    internal IMongoCollection<TenantAuditRecord> Records =>
        Database.GetCollection<TenantAuditRecord>(TenantAuditRecordIndexesMigration.CollectionName);

    internal IMongoCollection<PlatformAuditRecord> PlatformRecords =>
        Database.GetCollection<PlatformAuditRecord>(PlatformAuditRecordIndexesMigration.CollectionName);

    internal MongoRunTransaction Transactions => new(Client);

    public override async Task ResetDatabaseAsync()
    {
        await base.ResetDatabaseAsync();
        await new TenantAuditRecordIndexesMigration().Up(Database);
        await new PlatformAuditRecordIndexesMigration().Up(Database);
    }

    internal ServiceProvider CreateServices(int retentionDays = 365)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Audit:RetentionDays"] = retentionDays.ToString() })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton(Database);
        services.AddAuditFeature(configuration);
        services.AddSingleton(
            new TenantAuditActions(
                "pole/test-resource",
                [new TenantAuditAction(ActionId, AuditVisibility.ResourceReaders, ["replicas"])]));
        services.AddSingleton(
            new PlatformAuditActions("pole/test-target", [new PlatformAuditAction(PlatformActionId, ["displayName"])]));
        return services.BuildServiceProvider(validateScopes: true);
    }
}
