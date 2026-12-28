// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Primitives;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A user and a declaration change a backup destination in the same way, or are refused for the same reason.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class BackupDestinationCommandTests(
    MongoReplicaSetFixture fixture
) : BackupCommandTestBase(fixture)
{
    private protected override ComparedResource Resource { get; } = new(
        "BackupDestination",
        "BackupDestinations",
        "pole.backups/",
        "pole/backup-destination.",
        IsWorkload: false);

    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource) =>
    [
        new("registration", await Registrations.Find(OfResource(resource["_id"].ToString()!)).SingleAsync()),
    ];

    private IMongoCollection<BsonDocument> Registrations =>
        Fixture.Database.GetCollection<BsonDocument>("ResourceRegistrations");

    private static FilterDefinition<BsonDocument> OfResource(string id) => new BsonDocument("ResourceId", id);

    /// <summary>The binding of a user has its ID as its name; the declared one has the name of its manifest.</summary>
    [Fact]
    public async Task Creation_ends_in_the_same_state_with_both_keys_bound()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest());
        Saved(await SendAsync(Storage()));

        await AssertSameStateAsync();
        var bindings = (await SecretAsync()).Bindings;
        var (declared, requested) = (await DestinationAsync(Declared), await DestinationAsync(Requested));
        var bound = Assert.Single(bindings, item => item.Consumer.ResourceId == requested.Id);
        Assert.Equal(bound.Id, bound.Name);
        Assert.Equal(
            $"{Declared}-access",
            Assert.Single(bindings, item => item.Consumer.ResourceId == declared.Id).Name);
        Assert.All(
            bindings,
            item =>
            {
                Assert.Equal(SecretBindingUsage.BackupStorage, item.Usage);
                Assert.Equal(["access", "secret"], item.KeyMappings.Keys.Order(StringComparer.Ordinal));
            });
    }

    [Fact]
    public async Task The_same_values_change_nothing_for_a_user_and_for_Git()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest());
        Saved(await SendAsync(Storage()));
        var before = await CountsAsync();
        var secret = (await SecretAsync()).Revision;

        await ApplyAsync(StorageManifest());
        var requested = await DestinationAsync(Requested);
        Assert.Equal(
            new BackupSaved(requested.Id, requested.Revision, Changed: false),
            Saved(await SendAsync(Same(Storage()) with { Prefix = "/copies/" })));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(secret, (await SecretAsync()).Revision);
    }

    [Fact]
    public async Task Another_value_is_refused_with_the_name_of_its_field()
    {
        await PrepareAsync();
        await SupplyKeysAsync("other-keys");
        Saved(await SendAsync(Storage()));
        var stored = await DestinationAsync(Requested);
        var same = Same(Storage());

        foreach (var (command, field) in new[]
                 {
                     (same with { Endpoint = "https://other.example" }, "endpoint"),
                     (same with { Bucket = "other-bucket" }, "bucket"),
                     (same with { Prefix = "other" }, "prefix"),
                     (same with { Credentials = same.Credentials with { Secret = "other-keys" } },
                         "credentials.secret"),
                     (same with { Credentials = same.Credentials with { AccessKeyIdKey = "other" } },
                         "credentials.accessKeyIdKey"),
                     (same with { Credentials = same.Credentials with { SecretAccessKeyKey = "other" } },
                         "credentials.secretAccessKeyKey"),
                 })
            Assert.Equal(new BackupDestinationFieldFixed(field), Refused(await SendAsync(command)));

        Assert.Equal(stored, await DestinationAsync(Requested));
    }

    [Fact]
    public async Task A_missing_key_is_named_and_nothing_stays()
    {
        await PrepareAsync();
        var secret = await SecretAsync();

        var refused = Assert.IsType<BackupCredentialKeysMissing>(
            Refused(
                await SendAsync(
                    Storage() with { Credentials = new BackupStorageCredentials(Keys, "access", "wrong-key") })));

        Assert.Equal(["wrong-key"], refused.Keys.ToArray());
        await AssertNothingStaysAsync(secret);
    }

    /// <summary>The destination, its registration and the binding of the keys commit together or not at all.</summary>
    [Fact]
    public async Task A_failure_after_the_binding_leaves_neither_the_destination_nor_the_binding()
    {
        await PrepareAsync();
        var secret = await SecretAsync();

        FailEvents = true;
        await Assert.ThrowsAsync<InjectedOutboxFailure>(() => SendAsync(Storage()));

        await AssertNothingStaysAsync(secret);
        FailEvents = false;
        Saved(await SendAsync(Storage()));
    }

    [Fact]
    public async Task A_taken_name_is_refused_without_a_binding()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage(Declared)));
        var before = await CountsAsync();
        var secret = await SecretAsync();

        Assert.IsType<BackupDestinationNameAlreadyExists>(Refused(await SendAsync(Storage(Declared))));
        await AssertBlockedAsync(
            await Apply([.. PostgresSnapshot(), StorageManifest()]),
            nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(secret.Revision, (await SecretAsync()).Revision);
    }

    [Fact]
    public async Task Two_users_who_take_a_name_at_once_get_it_once()
    {
        await PrepareAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync(Storage())));

        Assert.Single(results, result => result.Value is BackupCommandOutcome { Value: BackupSaved });
        Assert.All(
            results.Where(result => result.Value is not BackupCommandOutcome { Value: BackupSaved }),
            result => Assert.IsType<BackupDestinationNameAlreadyExists>(Refused(result)));
        Assert.Single((await SecretAsync()).Bindings);
        await DestinationAsync(Requested);
    }

    [Fact]
    public async Task A_scope_that_the_group_does_not_have_is_refused()
    {
        await PrepareAsync();
        foreach (var scope in new[] { "missing", "NOT A NAME" })
            Assert.IsType<BackupDestinationScopeUnavailable>(
                Refused(await SendAsync(Storage() with { IsolationScope = scope })));

        // The Secret belongs to another scope of the same group.
        Assert.IsType<BackupDestinationCredentialGrantDenied>(
            Refused(await SendAsync(Storage() with { IsolationScope = null })));
        await AssertNothingStaysAsync(await SecretAsync());
    }

    /// <summary>Validation runs before authorization, which reads the names.</summary>
    [Fact]
    public async Task An_incomplete_request_is_refused_before_any_lookup()
    {
        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Storage("Storage"),
                     Storage(new string('a', 31)),
                     Storage() with { ResourceGroup = null! },
                     Storage() with { Credentials = null! },
                     Storage() with { Credentials = new BackupStorageCredentials("a\0b", "access", "secret") },
                     Storage() with { Credentials = new BackupStorageCredentials(Keys, "access", "access") },
                     Same(Storage()) with { Credentials = null! },
                     Same(Storage()) with { Endpoint = "https://user:password@storage.example" },
                 })
            Assert.IsType<RequestValidationRejected>(Rejection(await SendAsync(command)));
        await AssertNoDestinationAsync();
    }

    /// <summary>A user needs both permissions, and a Secret that the user cannot see does not exist for them.</summary>
    [Fact]
    public async Task A_user_needs_the_permission_for_the_group_and_for_the_secret()
    {
        await PrepareAsync();
        var secret = await SecretAsync();
        var elsewhere = Id();
        await Secrets.UpdateOneAsync(
            item => item.Id == secret.Id,
            Builders<Secret>.Update.Set(item => item.ResourceGroupId, elsewhere));

        Assert.Equal(
            BackupsPermissions.Write,
            await MissingAsync((secret.ResourceGroupId, TenantRole.Viewer), (elsewhere, TenantRole.Member)));
        Assert.Equal(
            SecretsPermissions.Write,
            await MissingAsync((secret.ResourceGroupId, TenantRole.Member), (elsewhere, TenantRole.Viewer)));
        Assert.Equal(
            "secrets.not-found",
            Assert.IsType<TenantResourceNotFound>(
                    Rejection(await SendAsync(Storage(), Roles((secret.ResourceGroupId, TenantRole.Member)))))
                .Problem.Code);
        await AssertNoDestinationAsync();

        async Task<string> MissingAsync(params (string Group, TenantRole Role)[] roles) => Assert
            .IsType<TenantPermissionRequired>(Rejection(await SendAsync(Storage(), Roles(roles))))
            .Permission;
    }

    /// <summary>Other resources take the names between the check of the roles and the handler.</summary>
    [Fact]
    public async Task A_command_uses_the_resources_that_were_authorized_and_not_those_with_their_names_now()
    {
        await PrepareAsync();
        var secret = await SecretAsync();
        Interruption.AfterAuthorization = async _ =>
        {
            Interruption.AfterAuthorization = null;
            await Secrets.UpdateOneAsync(
                item => item.Id == secret.Id,
                Builders<Secret>.Update.Set(item => item.Name, "renamed").Set(item => item.NormalizedName, "renamed"));
            await Secrets.InsertOneAsync(secret with { Id = Id() });
        };
        Saved(await SendAsync(Storage()));
        var authorized = await DestinationAsync(Requested);
        Assert.Equal(secret.Id, authorized.Storage.CredentialSecretId);

        var successor = authorized with { Id = Id() };
        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Same(Storage()), new DeleteBackupDestination(Data.TenantId, Requested),
                 })
        {
            await Destinations.DeleteManyAsync(FilterDefinition<BackupDestination>.Empty);
            await Destinations.InsertOneAsync(authorized);
            Interruption.AfterAuthorization = async _ =>
            {
                Interruption.AfterAuthorization = null;
                await Destinations.DeleteOneAsync(item => item.Id == authorized.Id);
                await Destinations.InsertOneAsync(successor);
            };

            Assert.Equal(new BackupNameNotFound("BackupDestination", Requested), Refused(await SendAsync(command)));
            Assert.Equal(successor, await DestinationAsync(Requested));
        }
    }

    [Fact]
    public async Task Another_version_than_the_one_a_user_saw_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        var current = await DestinationAsync(Requested);

        foreach (var stale in new[]
                 {
                     new ResourceVersion(current.Id, current.Revision + 1), new ResourceVersion(Id(), current.Revision),
                 })
        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Same(Storage()) with { ExpectedVersions = [stale] },
                     new DeleteBackupDestination(Data.TenantId, Requested, [stale]),
                 })
            Assert.Equal(new BackupRevisionChanged(current.Id), Refused(await SendAsync(command)));

        Saved(
            await SendAsync(
                new DeleteBackupDestination(
                    Data.TenantId,
                    Requested,
                    [new ResourceVersion(current.Id, current.Revision)])));
    }

    [Fact]
    public async Task A_user_cannot_change_what_Git_owns()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest());
        var current = await DestinationAsync(Declared);

        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Same(Storage(Declared)),
                     new DeleteBackupDestination(Data.TenantId, Declared),
                     new DeleteBackupDestination(
                         Data.TenantId,
                         Declared,
                         Accepted: new AcceptedBackupVersion(current.Id, current.Revision)),
                 })
            Assert.IsType<BackupDestinationGitOwned>(Refused(await SendAsync(command)));

        Assert.Equal(current, await DestinationAsync(Declared));
    }

    /// <summary>
    ///     Only a declaration leaves the keys unbound. The IDs of a user come from the authorization, so a user gets the
    ///     binding whatever else the command says.
    /// </summary>
    [Fact]
    public async Task A_user_cannot_replace_the_authorized_IDs_or_skip_the_binding()
    {
        await PrepareAsync();
        await SupplyKeysAsync("other-keys");
        var (secret, other) = (await SecretAsync(), await SecretAsync("other-keys"));

        var invented = new AcceptedBackupDestinationCreation(Id(), Id(), Id(), other.Id);
        Assert.NotEqual(invented.DestinationId, Saved(await SendAsync(Storage() with { Accepted = invented })).Id);

        var stored = await DestinationAsync(Requested);
        Assert.Equal(secret.Id, stored.Storage.CredentialSecretId);
        Assert.Equal(stored.Id, Assert.Single((await SecretAsync()).Bindings).Consumer.ResourceId);
        Assert.Equal(
            new BackupDestinationFieldFixed("bucket"),
            Refused(
                await SendAsync(
                    Same(Storage()) with
                    {
                        Bucket = "other-bucket", Accepted = new AcceptedBackupDestination(Id(), other.Id),
                    })));
        Assert.Equal(
            new BackupUpdateConflict(stored.Id),
            Refused(
                await SendAsync(
                    new DeleteBackupDestination(
                        Data.TenantId,
                        Requested,
                        Accepted: new AcceptedBackupVersion(Id(), 1)))));
    }

    [Fact]
    public async Task An_automation_actor_without_accepted_IDs_changes_nothing()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        var before = await CountsAsync();

        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Storage("other"), Same(Storage()), new DeleteBackupDestination(Data.TenantId, Requested),
                 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(command, new Automation()));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Removal_ends_in_the_same_state()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest());
        Saved(await SendAsync(Storage()));
        var ids = new[] { (await DestinationAsync(Declared)).Id, (await DestinationAsync(Requested)).Id };

        await RunRemovalAsync(PostgresSnapshot());
        Saved(await SendAsync(new DeleteBackupDestination(Data.TenantId, Requested)));

        Assert.Equal(0, await Destinations.CountDocumentsAsync(FilterDefinition<BackupDestination>.Empty));
        foreach (var id in ids)
        {
            Assert.Equal(0, await Registrations.CountDocumentsAsync(OfResource(id)));
            var history = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id)).Select(item => item.ActionId)
                .Where(action => action.StartsWith(Resource.AuditNamespace, StringComparison.Ordinal));
            Assert.Equal(["pole/backup-destination.created", "pole/backup-destination.deleted"], history);
        }
    }

    /// <summary>Every path that uses the keys, whether it succeeds, is refused or breaks.</summary>
    [Fact]
    public async Task No_result_document_or_log_contains_an_access_key()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest());
        List<object?> results = [Saved(await SendAsync(Storage()))];
        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Storage(),
                     Storage("other") with { Credentials = new BackupStorageCredentials(Keys, "access", "missing") },
                     Same(Storage()) with { Bucket = "other-bucket" },
                 })
            results.Add(Refused(await SendAsync(command)));
        FailEvents = true;
        results.Add((await Assert.ThrowsAsync<InjectedOutboxFailure>(() => SendAsync(Storage("broken")))).ToString());
        FailEvents = false;
        results.Add((await PlanAsync()).ToJson());
        results.Add(Saved(await SendAsync(new DeleteBackupDestination(Data.TenantId, Requested))));

        await Leaks.AssertNoneAsync(
            Fixture.Database,
            results,
            "log",
            "BackupDestinations",
            "OutboxMessages",
            "TenantAuditRecords",
            "GitOperationReceipts");
    }

    /// <summary>The database and the Secret of the setup exist, so only what belongs to a destination is counted.</summary>
    private async Task AssertNoDestinationAsync()
    {
        Assert.Equal(0, await Destinations.CountDocumentsAsync(FilterDefinition<BackupDestination>.Empty));
        Assert.Equal(
            0,
            await DbContext.OutboxMessages.CountDocumentsAsync(item =>
                item.EventType.StartsWith(Resource.EventNamespace)));
        Assert.Equal(
            0,
            await Fixture.Database
                .TenantAuditRecords()
                .CountDocumentsAsync(item => item.ActionId.StartsWith(Resource.AuditNamespace)));
    }

    private async Task AssertNothingStaysAsync(Secret before)
    {
        await AssertNoDestinationAsync();
        Assert.Equal(0, await Registrations.CountDocumentsAsync(new BsonDocument("DisplayName", Requested)));
        var secret = await SecretAsync();
        Assert.Equal(before.Revision, secret.Revision);
        Assert.Empty(secret.Bindings);
    }

    private static ResourceGroupRoles Roles(params (string Group, TenantRole Role)[] roles) =>
        new(roles.ToDictionary(item => item.Group, item => item.Role));
}
