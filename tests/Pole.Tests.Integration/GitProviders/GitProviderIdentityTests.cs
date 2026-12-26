// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.GitProviders.Application;
using Pole.Features.GitProviders.Application.Mongo;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Contracts;
using Pole.Features.GitProviders.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitProviders;

[Collection(IntegrationTestCollection.Global2)]
public sealed class GitProviderIdentityTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    [Fact]
    public async Task NamesAreTenantScopedImmutableAndResolvedWithoutCredentials()
    {
        await Indexes();
        var attempt = Attempt("production");
        var persistence = Persistence();
        var linked = Assert.IsType<LinkedGitProviderConnection>(
            (await persistence.UpsertConnectionAsync(
                attempt,
                Installation("42"),
                TestAuditActors.User,
                DateTime.UnixEpoch,
                default)).Value);
        var repeat = await persistence.UpsertConnectionAsync(
            attempt,
            Installation("42"),
            TestAuditActors.User,
            DateTime.UnixEpoch,
            default);
        Assert.Equal(linked, repeat.Value);
        Assert.IsType<GitProviderConnectionNameMismatch>(
            (await persistence.UpsertConnectionAsync(
                attempt with { TechnicalName = "renamed" },
                Installation("42"),
                TestAuditActors.User,
                DateTime.UnixEpoch,
                default)).Value);
        Assert.IsType<GitProviderConnectionNameConflict>(
            (await persistence.UpsertConnectionAsync(
                attempt,
                Installation("43"),
                TestAuditActors.User,
                DateTime.UnixEpoch,
                default)).Value);

        var foreignTenant = ObjectId.GenerateNewId().ToString();
        using var provider = new ServiceCollection().AddSingleton(Fixture.Database)
            .AddGitProvidersFeature(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var finder = provider.GetRequiredService<FindNamedGitProviderConnection>();
        Assert.Equal(
            new NamedGitProviderConnectionFound(linked.Id),
            (await finder(new NamedGitProviderConnectionRequest(attempt.TenantId, attempt.TechnicalName))).Value);
        Assert.IsType<NamedGitProviderConnectionNotFound>(
            (await finder(new NamedGitProviderConnectionRequest(foreignTenant, attempt.TechnicalName))).Value);
        Assert.IsType<LinkedGitProviderConnection>(
            (await persistence.UpsertConnectionAsync(
                attempt with { TenantId = foreignTenant },
                Installation("44"),
                TestAuditActors.User,
                DateTime.UnixEpoch,
                default)).Value);
        Assert.Equal(
            2,
            await DbContext.GitProviderConnections.CountDocumentsAsync(FilterDefinition<GitProviderConnection>.Empty));
        Assert.Equal(
            2,
            await DbContext.CountAllOutboxMessagesAsync("pole.git-providers/v1/git-provider-connection-changed"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentNamesHaveOneOwnerAndOnlyAcceptedOutbox(bool sameInstallation)
    {
        await Indexes();
        var attempt = Attempt("production");
        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 4)
                .Select(index =>
                    Persistence()
                        .UpsertConnectionAsync(
                            attempt,
                            Installation(sameInstallation ? "42" : (42 + index).ToString()),
                            TestAuditActors.User,
                            DateTime.UnixEpoch,
                            default)));

        Assert.Equal(
            1,
            await DbContext.GitProviderConnections.CountDocumentsAsync(FilterDefinition<GitProviderConnection>.Empty));
        Assert.Equal(
            1,
            await DbContext.CountAllOutboxMessagesAsync("pole.git-providers/v1/git-provider-connection-changed"));
        Assert.Equal(sameInstallation ? 4 : 1, outcomes.Count(item => item.Value is LinkedGitProviderConnection));
        Assert.All(
            outcomes.Where(item => item.Value is not LinkedGitProviderConnection),
            item => Assert.IsType<GitProviderConnectionNameConflict>(item.Value));
    }

    private GitHubSetupPersistence Persistence() => new(
        Fixture.Database.GetCollection<GitHubSetupAttempt>("GitHubSetupAttempts"),
        DbContext.GitProviderConnections,
        Services.GetRequiredService<MongoRunTransaction>(),
        Fixture.StoreOutboxWrites,
        Services.GetRequiredService<AppendTenantAuditRecord>());

    private Task Indexes() => DbContext.GitProviderConnections.Indexes.CreateManyAsync(
    [
        new CreateIndexModel<GitProviderConnection>(
            Builders<GitProviderConnection>.IndexKeys
                .Ascending(item => item.TenantId)
                .Ascending(item => item.TechnicalName),
            new CreateIndexOptions { Unique = true, Name = GitProviderConnectionIndexes.TechnicalName }),
        new CreateIndexModel<GitProviderConnection>(
            Builders<GitProviderConnection>.IndexKeys
                .Ascending(item => item.Provider)
                .Ascending(item => item.ExternalInstallationId),
            new CreateIndexOptions { Unique = true, Name = GitProviderConnectionIndexes.Installation }),
    ]);

    private GitHubSetupAttempt Attempt(string name) => GitHubSetupAttemptFactory.Create(
        Data.TenantId,
        Data.UserId,
        name,
        "state",
        GitHubSetupAttemptFactory.DefaultOptions);

    private static GitHubInstallationMetadata Installation(string id) => new(
        id,
        "account",
        "display",
        GitProviderAccountType.Organization,
        GitProviderRepositorySelection.All);
}
