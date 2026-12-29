// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The shared contract for backup destinations, whose list is one unpaged array without a group filter, plus
///     the credential Secret that creation grants to the destination: it needs write access to that Secret.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class BackupDestinationsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/backups/destinations";
    private const string StaleVersion = "\"000000000000000000000000.1\"";

    // Changes and deletions address the destination by its name.
    private readonly Dictionary<string, string> _names = [];

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "backups.not-found";

    protected override bool ListFiltersByResourceGroup => false;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var destination = await Fixture.DbContext.InsertBackupDestinationAsync(tenantId, resourceGroupId, name);
        _names.Add(destination.Id, name);
        return destination.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) => Fixture.Database
        .BackupDestinations()
        .CountDocumentsAsync(destination => destination.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) => [$"{Route}/{resourceId}"];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var destination = await Fixture.Database
            .BackupDestinations()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        return $"revision={destination.Revision};fence={destination.ReferenceFence};storage={destination.Storage}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "update",
            "PUT",
            $"{Route}/{_names[resourceId]}",
            BackupsPermissions.Write,
            TenantRole.Member,
            new
            {
                endpoint = "https://s3.example.test",
                bucket = "backups",
                prefix = "updated",
                credentials = new
                    { secret = "missing", accessKeyIdKey = "access-key", secretAccessKeyKey = "secret-key" },
            }),
    ];

    // Another version is refused once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "delete",
        "DELETE",
        $"{Route}/{_names[resourceId]}",
        BackupsPermissions.Delete,
        TenantRole.Member,
        IfMatch: StaleVersion);

    protected override GuardedAction Create(string resourceGroupId) => CreateWith(
        resourceGroupId,
        ObjectId.GenerateNewId().ToString());

    /// <summary>The destination list is one array of every visible destination.</summary>
    protected override async Task<IReadOnlyList<string>> ReadAllPagesAsync(string? resourceGroupId, int expectedTotal)
    {
        using var response = await Client.GetAsync(Route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{Route}: {body}");
        using var document = JsonDocument.Parse(body);
        var ids = document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(expectedTotal, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        return ids;
    }

    [Fact]
    public async Task Creating_with_a_credential_in_a_hidden_group_is_the_secrets_not_found()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);
        var credential = await SeedSecretAsync(Hidden.Id);
        var before = await CountResourcesAsync(Data.TenantId);

        var create = CreateWith(VisibleA.Id, credential);
        var body = await AssertNotFoundAsync(HttpMethod.Post, create.Route, create.Body);

        Assert.Contains("secrets.not-found", body);
        Assert.Equal(before, await CountResourcesAsync(Data.TenantId));
    }

    [Fact]
    public async Task Creating_needs_write_access_to_the_credential_in_its_group()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Viewer });
        var credential = await SeedSecretAsync(VisibleC.Id);
        var before = await CountResourcesAsync(Data.TenantId);

        await AssertForbiddenAsync(CreateWith(VisibleA.Id, credential) with { Permission = SecretsPermissions.Write });

        Assert.Equal(before, await CountResourcesAsync(Data.TenantId));
    }

    private static GuardedAction CreateWith(string resourceGroupId, string credentialSecretId) => new(
        "create",
        "POST",
        Route,
        BackupsPermissions.Write,
        TenantRole.Member,
        Body("scoped-create", resourceGroupId, credentialSecretId));

    private static DestinationBody Body(
        string name,
        string resourceGroupId,
        string credentialSecretId) => new(
        name,
        resourceGroupId,
        ObjectId.GenerateNewId().ToString(),
        "https://s3.example.test",
        "backups",
        name,
        credentialSecretId,
        "access-key",
        "secret-key");

    private async Task<string> SeedSecretAsync(string resourceGroupId)
    {
        var secret = SecretFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            Data.TenantId,
            resourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            "credential",
            "tests",
            ["access-key", "secret-key"],
            DateTime.UtcNow);
        await Fixture.Database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);
        return secret.Id;
    }

    private sealed record DestinationBody(
        string Name,
        string ResourceGroupId,
        string IsolationScopeId,
        string Endpoint,
        string Bucket,
        string Prefix,
        string CredentialSecretId,
        string AccessKeyIdKey,
        string SecretAccessKeyKey
    );
}
