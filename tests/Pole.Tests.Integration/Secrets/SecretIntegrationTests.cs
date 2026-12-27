// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Encryption;
using Pole.Features.Audit.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.IsolationScopes;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Consumers;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Mediator;
using Pole.ResultType;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed partial class SecretIntegrationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private IMongoCollection<SecretVersion> Versions => Fixture.Database.GetCollection<SecretVersion>("SecretVersions");

    [Fact]
    public async Task Binding_submodels_round_trip_current_mongo_documents_without_migration()
    {
        var secret = SecretFactory
            .Create(Id(), Data.TenantId, Id(), Id(), "current-bindings", "test", ["password", "user"], DateTime.UtcNow)
            .Bind(
                SecretBinding.Create(Id(), "pole/web-service", Id(), new AllSecretDeployments(), [])
                    .RequireKeysThroughRollout(["password"])
                    .RequireKeysThroughRollout(["user"]),
                DateTime.UtcNow);
        await Fixture.Database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);

        var restored = await Services.GetRequiredService<LoadSecretById>()(secret.TenantId, secret.Id, default);
        var binding = Assert.Single(Assert.IsType<Secret>(restored).Bindings);
        Assert.Equal(secret.Bindings.Single().Consumer, binding.Consumer);
        Assert.Equal(["user"], binding.Pins.Required.ToArray());
        Assert.Equal(["password"], binding.Pins.Retained.ToArray());
        Assert.Throws<InvalidOperationException>(() => restored!.Rotate(["user"], DateTime.UtcNow));
    }

    [Theory]
    [InlineData("key", ConsumerSecretReferenceError.SecretKeyUnavailable)]
    [InlineData("coverage", ConsumerSecretReferenceError.SecretDeploymentCoverageUnavailable)]
    [InlineData("scope", ConsumerSecretReferenceError.SecretBindingUnavailable)]
    [InlineData("tenant", ConsumerSecretReferenceError.SecretBindingUnavailable)]
    public async Task Consumer_references_reject_unauthorized_keys_incomplete_coverage_foreign_scope_or_tenant(
        string scenario,
        ConsumerSecretReferenceError reason)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "authority-refs",
                new Dictionary<string, string> { ["password"] = "synthetic", ["other"] = "synthetic" }));
        var consumer = await Consumer(group);
        var bound = Assert.IsType<Secret>(
            await BindAsync(group.TenantId, secret.Id, consumer.ResourceId, ("password", "APP_PASSWORD")));
        if (scenario == "coverage")
        {
            var limited = bound.Bindings[0] with { Selection = new SelectedSecretDeployments([consumer.Id]) };
            await Fixture.Database
                .GetCollection<Secret>("Secrets")
                .ReplaceOneAsync(item => item.Id == secret.Id, bound with { Bindings = [limited] });
            await DbContext.ResourceDeployments.InsertOneAsync(AdditionalDeployment(consumer));
        }

        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var result = await Services.GetRequiredService<AdmitConsumerSecretReferences>()(
            new AdmitConsumerSecretReferencesRequest(
                TenantId: scenario == "tenant" ? Id() : group.TenantId,
                ResourceGroupId: group.Id,
                IsolationScopeId: scenario == "scope" ? Id() : group.DefaultIsolationScopeId,
                ConsumerType: ResourceTypeId.Create("pole/web-service"),
                ConsumerId: consumer.ResourceId,
                PreviousReferences: [],
                DesiredReferences:
                [new ConsumerSecretKeyReference(secret.Id, scenario == "key" ? "other" : "password")],
                Availability: ConsumerSecretAvailabilityPolicy.RequireAvailable,
                Retention: PreviousSecretReferenceRetention.DoNotRetain),
            session: session,
            ct: default);
        Assert.Equal(reason, Assert.IsType<ConsumerSecretReferenceUnavailable>(result.Value).Reason);
        await session.AbortTransactionAsync();
        Assert.Empty(
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!.Bindings.Single()
            .Pins.Required);
    }

    [Fact]
    public async Task
        Consumer_references_pin_keys_without_changing_version_and_removal_releases_only_that_consumers_pins()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "logical-refs", Values()));
        var first = await Consumer(group);
        var second = await Consumer(group);
        Metadata(await BindAsync(group.TenantId, secret.Id, first.ResourceId));
        Metadata(await BindAsync(group.TenantId, secret.Id, second.ResourceId));
        var before = (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!;
        var admit = Services.GetRequiredService<AdmitConsumerSecretReferences>();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var admitted = await admit(
            new AdmitConsumerSecretReferencesRequest(
                TenantId: group.TenantId,
                ResourceGroupId: group.Id,
                IsolationScopeId: group.DefaultIsolationScopeId,
                ConsumerType: ResourceTypeId.Create("pole/web-service"),
                ConsumerId: first.ResourceId,
                PreviousReferences: [],
                DesiredReferences: [new ConsumerSecretKeyReference(secret.Id, "password")],
                Availability: ConsumerSecretAvailabilityPolicy.RequireAvailable,
                Retention: PreviousSecretReferenceRetention.DoNotRetain),
            session: session,
            ct: default);
        Assert.IsType<ConsumerSecretReferencesAdmitted>(admitted.Value);
        await session.CommitTransactionAsync();
        var pinned = (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!;
        Assert.Equal(before.Revision, pinned.Revision);
        Assert.Equal(before.CurrentVersion, pinned.CurrentVersion);
        Assert.Equal(
            new[] { "password" },
            pinned.Bindings.Single(item => item.Consumer.ResourceId == first.ResourceId).Pins.Required.ToArray());
        Assert.Empty(pinned.Bindings.Single(item => item.Consumer.ResourceId == second.ResourceId).Pins.Required);
        AssertError<SecretKeysInUse>(
            await RotateAsync(
                group.TenantId,
                secret.Id,
                1,
                new Dictionary<string, string> { ["other"] = "new-value" }));
        session.StartTransaction();
        var removed = await admit(
            new AdmitConsumerSecretReferencesRequest(
                TenantId: group.TenantId,
                ResourceGroupId: group.Id,
                IsolationScopeId: group.DefaultIsolationScopeId,
                ConsumerType: ResourceTypeId.Create("pole/web-service"),
                ConsumerId: first.ResourceId,
                PreviousReferences: [new ConsumerSecretKeyReference(secret.Id, "password")],
                DesiredReferences: [],
                Availability: ConsumerSecretAvailabilityPolicy.RequireAvailable,
                Retention: PreviousSecretReferenceRetention.DoNotRetain),
            session: session,
            ct: default);
        Assert.IsType<ConsumerSecretReferencesAdmitted>(removed.Value);
        await session.CommitTransactionAsync();
        Metadata(
            await RotateAsync(
                group.TenantId,
                secret.Id,
                1,
                new Dictionary<string, string> { ["other"] = "new-value" }));
    }

    [Theory]
    [InlineData(PreviousSecretReferenceRetention.DoNotRetain, false)]
    [InlineData(PreviousSecretReferenceRetention.KeepUntilRolloutConfirmed, true)]
    public async Task Reference_retention_policy_controls_old_keys_without_releasing_existing_rollout_pins(
        PreviousSecretReferenceRetention retention,
        bool retainsOldKey)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "retention",
                new Dictionary<string, string> { ["password"] = "synthetic", ["other"] = "synthetic" }));
        var consumer = await Consumer(group);
        Metadata(await BindAsync(group.TenantId, secret.Id, consumer.ResourceId));
        var admit = Services.GetRequiredService<AdmitConsumerSecretReferences>();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<ConsumerSecretReferencesAdmitted>(
            (await admit(
                new AdmitConsumerSecretReferencesRequest(
                    TenantId: group.TenantId,
                    ResourceGroupId: group.Id,
                    IsolationScopeId: group.DefaultIsolationScopeId,
                    ConsumerType: ResourceTypeId.Create("pole/web-service"),
                    ConsumerId: consumer.ResourceId,
                    PreviousReferences: [],
                    DesiredReferences: [new ConsumerSecretKeyReference(secret.Id, "password")],
                    Availability: ConsumerSecretAvailabilityPolicy.RequireAvailable,
                    Retention: retention),
                session: session,
                ct: default)).Value);
        await session.CommitTransactionAsync();
        session.StartTransaction();
        Assert.IsType<ConsumerSecretReferencesAdmitted>(
            (await admit(
                new AdmitConsumerSecretReferencesRequest(
                    TenantId: group.TenantId,
                    ResourceGroupId: group.Id,
                    IsolationScopeId: group.DefaultIsolationScopeId,
                    ConsumerType: ResourceTypeId.Create("pole/web-service"),
                    ConsumerId: consumer.ResourceId,
                    PreviousReferences: [new ConsumerSecretKeyReference(secret.Id, "password")],
                    DesiredReferences: [new ConsumerSecretKeyReference(secret.Id, "other")],
                    Availability: ConsumerSecretAvailabilityPolicy.RequireAvailable,
                    Retention: retention),
                session: session,
                ct: default)).Value);
        await session.CommitTransactionAsync();

        var current = await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default);
        var pins = Assert.Single(current!.Bindings).Pins;
        Assert.Equal(["other"], pins.Required.ToArray());
        Assert.Equal(retainsOldKey ? ["password"] : Array.Empty<string>(), pins.Retained.ToArray());
    }

    [Theory]
    [InlineData(ConsumerSecretAvailabilityPolicy.RequireAvailable, false)]
    [InlineData(ConsumerSecretAvailabilityPolicy.AllowUnavailableForCleanup, true)]
    public async Task Availability_policy_allows_independent_cleanup_of_missing_secrets(
        ConsumerSecretAvailabilityPolicy availability,
        bool admitted)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var result = await Services.GetRequiredService<AdmitConsumerSecretReferences>()(
            new AdmitConsumerSecretReferencesRequest(
                TenantId: Data.TenantId,
                ResourceGroupId: Id(),
                IsolationScopeId: Id(),
                ConsumerType: ResourceTypeId.Create("pole/web-service"),
                ConsumerId: Id(),
                PreviousReferences: [],
                DesiredReferences: [new ConsumerSecretKeyReference(Id(), "key")],
                Availability: availability,
                Retention: PreviousSecretReferenceRetention.DoNotRetain),
            session: session,
            ct: default);
        Assert.Equal(admitted, result is ConsumerSecretReferencesAdmitted);
        await session.AbortTransactionAsync();
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private static Dictionary<string, string> Values(string value = "synthetic-password") => new()
    {
        ["password"] = value,
    };

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
    }

    [Fact]
    public async Task IndexesUseSerializedIdentityAndTenantScope()
    {
        using var cursor = await Fixture.Database.GetCollection<BsonDocument>("Secrets").Indexes.ListAsync();
        var indexes = await cursor.ToListAsync();
        Assert.Contains(
            indexes,
            index => index["key"].AsBsonDocument.Equals(new BsonDocument { { "TenantId", 1 }, { "_id", 1 } }));
        Assert.Contains(
            indexes,
            index => index["key"]
                .AsBsonDocument
                .Equals(
                    new BsonDocument
                    {
                        { "TenantId", 1 },
                        { "Bindings.Consumer.ResourceType", 1 },
                        { "Bindings.Consumer.ResourceId", 1 },
                    }));
        Assert.Contains(
            indexes,
            index => index.GetValue("unique", false).AsBoolean && index["key"]
                .AsBsonDocument
                .Equals(
                    new BsonDocument
                    {
                        { "TenantId", 1 },
                        { "NormalizedName", 1 },
                    }));
    }

    [Fact]
    public async Task NamesAreUniqueAcrossGroupsAndScopesButIndependentAcrossTenantsAndResourceTypes()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("first"));
        var otherGroup = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("second"));
        var foreignGroup = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("foreign", Id()));
        var scope = IsolationScopeFactory.CreateAdditional(
            group.TenantId,
            group.Id,
            "additional",
            IsolationScopeFactory.DefaultOptions);
        await DbContext.IsolationScopes.InsertOneAsync(scope);
        Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "payment-provider", Values()));

        AssertError<SecretNameAlreadyExists>(
            await CreateAsync(
                group.TenantId,
                otherGroup.Id,
                otherGroup.DefaultIsolationScopeId,
                "payment-provider",
                Values()));
        AssertError<SecretNameAlreadyExists>(
            await CreateAsync(group.TenantId, group.Id, scope.Id, "payment-provider", Values()));
        Metadata(
            await CreateAsync(
                foreignGroup.TenantId,
                foreignGroup.Id,
                foreignGroup.DefaultIsolationScopeId,
                "payment-provider",
                Values()));

        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var registration = await Services.GetRequiredService<IResourceRegistrar>()
            .RegisterAsync(
                new RegisterResourceRequest(
                    TenantId: group.TenantId,
                    ResourceGroupId: group.Id,
                    Resource: new ResourceRegistrationDescriptor(
                        ResourceTypeId.Create("pole/web-service"),
                        Id(),
                        "payment-provider")),
                session: session);
        Assert.IsType<RegisteredResource>(registration.Value);
        await session.CommitTransactionAsync();
        Assert.Equal(
            2,
            await Versions.CountDocumentsAsync(version =>
                version.TenantId == group.TenantId || version.TenantId == foreignGroup.TenantId));
        Assert.Equal(
            2,
            await DbContext.CountOutboxMessagesAsync(group.TenantId, "pole.secrets/v1/secret-changed") +
            await DbContext.CountOutboxMessagesAsync(foreignGroup.TenantId, "pole.secrets/v1/secret-changed"));
    }

    [Fact]
    public async Task ConcurrentCreatesInDifferentGroupsReserveExactlyOneTenantName()
    {
        var first = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("first"));
        var second = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("second"));
        var outcomes = await Task.WhenAll(
            CreateAsync(first.TenantId, first.Id, first.DefaultIsolationScopeId, "shared-name", Values()),
            CreateAsync(second.TenantId, second.Id, second.DefaultIsolationScopeId, "shared-name", Values()));
        Assert.Single(outcomes, outcome => outcome is Secret);
        Assert.Single(outcomes, outcome => outcome is SecretNameAlreadyExists);
        Assert.Equal(
            1,
            await Versions.CountDocumentsAsync(
                Builders<SecretVersion>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.Equal(1, await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.secrets/v1/secret-changed"));
    }

    [Fact]
    public async Task DeletedNameCanBeReusedWithANewIdentityAndNoOldVersions()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var first = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "reusable", Values()));
        await DeleteAsync(group.TenantId, first.Id);
        var replacement = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "reusable", Values()));
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Equal(1, replacement.CurrentVersion);
        Assert.Null(await Services.GetRequiredService<LoadSecretById>()(group.TenantId, first.Id, default));
        Assert.Equal(0, await Versions.CountDocumentsAsync(version => version.SecretId == first.Id));
    }

    [Fact]
    public async Task CreateRotate_ReadsOnlyMetadata_StoresEncryptedImmutableVersions_AndFencesTenants()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "credentials", Values()));
        var first = await Versions.Find(x => x.SecretId == created.Id).SingleAsync();
        Assert.DoesNotContain("synthetic-password", first.ToJson());
        Assert.DoesNotContain("Ciphertext", JsonSerializer.Serialize(created));
        var decrypted = await Services.GetRequiredService<IEnvelopeEncryptionService>()
            .DecryptAsync(
                first.Value,
                EnvelopeEncryptionContext.ForTenant(group.TenantId, "Secret", created.Id, "values", 1));
        Assert.IsType<byte[]>(decrypted.Value);
        Assert.Null(await Services.GetRequiredService<LoadSecretById>()(Id(), created.Id, default));
        AssertError<TenantResourceNotFound>(await RotateAsync(Id(), created.Id, 1, Values()));
        var rotated = Metadata(await RotateAsync(group.TenantId, created.Id, 1, Values("rotated-password")));
        Assert.Equal(2, rotated.CurrentVersion);
        Assert.Equal(2, await Versions.CountDocumentsAsync(x => x.SecretId == created.Id));
        Assert.Equal(first.ToJson(), (await Versions.Find(x => x.Id == first.Id).SingleAsync()).ToJson());
        AssertError<SecretRevisionChanged>(await RotateAsync(group.TenantId, created.Id, 1, Values()));
        AssertError<SecretNameAlreadyExists>(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "credentials", Values()));
        var outbox = await DbContext.OutboxMessages
            .Find(Builders<OutboxMessage>.Filter.Eq(item => item.TenantId, Data.TenantId))
            .ToListAsync();
        Assert.DoesNotContain("synthetic-password", outbox.ToJson());
        Assert.DoesNotContain("rotated-password", outbox.ToJson());
        Assert.DoesNotContain("Ciphertext", outbox.ToJson());
        var events = outbox.Where(x => x.EventType == "pole.secrets/v1/secret-changed")
            .Select(x => JsonSerializer.Deserialize<SecretChangedEvent>(
                x.PayloadJson,
                EventExtensions.SerializerOptions)!)
            .OrderBy(x => x.Version)
            .ToArray();
        Assert.Equal(2, events.Length);
        Assert.IsType<SecretCreated>(events[0].Change);
        Assert.IsType<SecretRotated>(events[1].Change);
        Assert.All(events, evt => Assert.Equal(group.TenantId, evt.EventCore.TenantId));
    }

    [Fact]
    public async Task BindingsShareOnlyWithinScope_AndCleanupOnlyDeletedConsumer()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "shared", Values()));
        var first = await Consumer(group);
        var second = await Consumer(group);
        Metadata(await BindAsync(group.TenantId, secret.Id, first.ResourceId, ("password", "PASSWORD")));
        Metadata(await BindAsync(group.TenantId, secret.Id, second.ResourceId));
        Assert.Equal(
            2,
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!.Bindings.Length);
        AssertError<SecretBindingsRemain>(await DeleteAsync(group.TenantId, secret.Id));
        AssertError<SecretKeysInUse>(
            await RotateAsync(
                group.TenantId,
                secret.Id,
                1,
                new Dictionary<string, string>
                {
                    ["other"] = "x",
                }));
        var otherGroup = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("other"));
        var foreign = await Consumer(otherGroup);
        AssertError<SecretConsumerUnavailable>(await BindAsync(group.TenantId, secret.Id, foreign.ResourceId));
        var otherScope = IsolationScopeFactory.CreateAdditional(
            group.TenantId,
            group.Id,
            "other",
            IsolationScopeFactory.DefaultOptions);
        await DbContext.IsolationScopes.InsertOneAsync(otherScope);
        var scoped = await Consumer(group, otherScope.Id);
        AssertError<SecretConsumerUnavailable>(await BindAsync(group.TenantId, secret.Id, scoped.ResourceId));
        AssertError<TenantResourceNotFound>(await BindAsync(Id(), secret.Id, first.ResourceId));
        await Services.GetRequiredService<RemoveConsumerSecretBindings>()(
            Id(),
            group.Id,
            "pole/web-service",
            first.ResourceId,
            default);
        Assert.Equal(
            2,
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!.Bindings.Length);
        await Services.GetRequiredService<RemoveConsumerSecretBindings>()(
            group.TenantId,
            group.Id,
            "pole/web-service",
            first.ResourceId,
            default);
        await Services.GetRequiredService<RemoveConsumerSecretBindings>()(
            group.TenantId,
            group.Id,
            "pole/web-service",
            first.ResourceId,
            default);
        var remaining = Assert.Single(
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!.Bindings);
        Assert.Equal(second.ResourceId, remaining.Consumer.ResourceId);
        Metadata(await DetachAsync(group.TenantId, secret.Id, remaining.Id));
        Assert.IsType<SecretSaved>(await DeleteAsync(group.TenantId, secret.Id));
        Assert.Equal(0, await Versions.CountDocumentsAsync(x => x.SecretId == secret.Id));
    }

    [Fact]
    public async Task RetainedSecretPreventsGroupAndScopeDeletion()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var scope = IsolationScopeFactory.CreateAdditional(
            group.TenantId,
            group.Id,
            "secret-scope",
            IsolationScopeFactory.DefaultOptions);
        await DbContext.IsolationScopes.InsertOneAsync(scope);
        Metadata(await CreateAsync(group.TenantId, group.Id, scope.Id, "retained", Values()));
        var scopeResult = await Services.GetRequiredService<BeginIsolationScopeDeletion>()(
            group.TenantId,
            group.Id,
            scope.Id,
            new AuditUserActor(Data.UserId, Data.UserEmail));
        Assert.True(scopeResult is IsolationScopeDeletionError error && error is IsolationScopeReferenced);
        var groupResult = await Services.GetRequiredService<BeginResourceGroupDeletion>()(
            group.TenantId,
            group.Id,
            new AuditUserActor(Data.UserId, Data.UserEmail));
        Assert.True(
            groupResult is ResourceGroupDeletionError groupError && groupError is ResourceGroupContainsResources);
    }

    [Fact]
    public async Task ConcurrentRotationsCommitExactlyOneVersionAndEvent()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "race", Values()));
        var results = await Task.WhenAll(
            RotateAsync(group.TenantId, secret.Id, 1, Values("a")),
            RotateAsync(group.TenantId, secret.Id, 1, Values("b")));
        Assert.Single(results, x => x is Secret);
        Assert.Single(results, x => x is SecretRevisionChanged);
        Assert.Equal(2, await Versions.CountDocumentsAsync(x => x.SecretId == secret.Id));
        Assert.Equal(2, await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.secrets/v1/secret-changed"));
    }

    [Fact]
    public async Task MutationAndOutboxAreAtomic_WhenOutboxWriteFails()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        await using var provider = TestServiceProviderFactory.Create(
            Fixture,
            services => services.AddSingleton<StoreOutboxWrites>((
                _, _,
                _) => throw new InvalidOperationException("Synthetic outbox failure")));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SecretUserCommands(provider, Data.User).CreateAsync(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "rollback",
                Values()));
        Assert.Equal("Synthetic outbox failure", failure.Message);
        Assert.Empty(
            (await Services.GetRequiredService<LoadSecretPage>()(
                TenantReadScope.AllGroups(group.TenantId),
                owner: null,
                after: null,
                50,
                default)).Items);
        Assert.Equal(
            0,
            await Versions.CountDocumentsAsync(
                Builders<SecretVersion>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.False(
            await DbContext.ResourceRegistrations
                .Find(x => x.TenantId == group.TenantId && x.ResourceTypeId == "pole/secret")
                .AnyAsync());
        Assert.Equal(0, await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.secrets/v1/secret-changed"));
    }

    [Fact]
    public async Task RotationVersusBindingCannotRemoveABoundKey()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "rotation-bind", Values()));
        var consumer = await Consumer(group);
        var outcomes = await Task.WhenAll(
            RotateAsync(
                group.TenantId,
                secret.Id,
                1,
                new Dictionary<string, string>
                {
                    ["other"] = "value",
                }),
            BindAsync(group.TenantId, secret.Id, consumer.ResourceId, ("password", "PASSWORD")));
        Assert.Single(outcomes, x => x is Secret);
        Assert.Single(outcomes, x => x is SecretRevisionChanged or SecretKeysInUse or UnknownSecretBindingKeys);
        var current = await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default);
        Assert.NotNull(current);
        Assert.True(current.Bindings.Length == 0 || current.KeyNames.Contains("password"));
    }

    [Fact]
    public async Task DeletionVersusBindingCannotLeaveAnOrphanBinding()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "delete-bind", Values()));
        var consumer = await Consumer(group);
        var outcomes = await Task.WhenAll(
            DeleteAsync(group.TenantId, secret.Id),
            BindAsync(group.TenantId, secret.Id, consumer.ResourceId));
        Assert.Single(outcomes, x => x is SecretBindingsRemain or SecretNameNotFound or TenantResourceNotFound);
        var current = await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default);
        Assert.True(current is null || current.Bindings.Length == 1);
        Assert.Equal(current is null ? 0 : 1, await Versions.CountDocumentsAsync(x => x.SecretId == secret.Id));
    }

    [Fact]
    public async Task A_binding_covers_later_placements_of_its_consumer()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var dynamicSecret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "dynamic", Values()));
        var consumer = await Consumer(group);
        Metadata(await BindAsync(group.TenantId, dynamicSecret.Id, consumer.ResourceId));
        var later = AdditionalDeployment(consumer);
        await DbContext.ResourceDeployments.InsertOneAsync(later);
        var dynamicUsage = await UsageAsync(
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, dynamicSecret.Id, default))!,
            default);
        Assert.Equal(2, Assert.Single(dynamicUsage).AffectedDeploymentIds.Length);
    }

    [Fact]
    public async Task UnregisterPublishesDurableCleanupEvent_AndRejectsNewBindings()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var secret = Metadata(
            await CreateAsync(group.TenantId, group.Id, group.DefaultIsolationScopeId, "unregister", Values()));
        var consumer = await Consumer(group);
        Metadata(await BindAsync(group.TenantId, secret.Id, consumer.ResourceId));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await Services.GetRequiredService<IResourceRegistrar>()
            .UnregisterAsync(
                new UnregisterResourceRequest(
                    TenantId: group.TenantId,
                    ResourceGroupId: group.Id,
                    ResourceTypeId: ResourceTypeId.Create("pole/web-service"),
                    ResourceId: consumer.ResourceId),
                session: session);
        await session.CommitTransactionAsync();
        Assert.Equal(
            1,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.resource-groups/v1/resource-unregistered"));
        var cleanup = new RemoveSecretBindingsOnResourceUnregistered(
            Services.GetRequiredService<RemoveConsumerSecretBindings>());
        await cleanup.Handle(
            new ResourceUnregisteredEvent(group.Id, "pole/web-service", consumer.ResourceId)
            {
                EventCore = EventCore.Create(group.TenantId),
            });
        Assert.Empty(
            (await Services.GetRequiredService<LoadSecretById>()(group.TenantId, secret.Id, default))!.Bindings);
        AssertError<SecretConsumerUnavailable>(await BindAsync(group.TenantId, secret.Id, consumer.ResourceId));
    }

    private async Task<ResourceDeployment> Consumer(ResourceGroup group, string? scopeId = null)
    {
        var resourceId = Id();
        var name = "web-" + resourceId;
        await DbContext.InsertWebServiceAsync(Data.SeedWebService(group.Id, group.TenantId, name, resourceId));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var registration = await Services.GetRequiredService<IResourceRegistrar>()
            .RegisterAsync(
                new RegisterResourceRequest(
                    TenantId: group.TenantId,
                    ResourceGroupId: group.Id,
                    Resource: new ResourceRegistrationDescriptor(
                        ResourceTypeId.Create("pole/web-service"),
                        resourceId,
                        name)),
                session: session);
        Assert.IsType<RegisteredResource>(registration.Value);
        await session.CommitTransactionAsync();
        var now = DateTime.UtcNow;
        var placement = ResolvedResourcePlacement.Create(
            Id(),
            TestData.DefaultDeploymentTargetId,
            "test-namespace",
            1,
            1,
            ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
            null,
            ResourceDeploymentTestData.Compute(),
            now);
        var deployment = ResourceDeploymentFactory.Create(
            group.TenantId,
            ResourceTypeId.Create("pole/web-service"),
            resourceId,
            group.Id,
            scopeId ?? group.DefaultIsolationScopeId,
            placement,
            ResourcePlacementCapability.MultiTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = Id(),
                CreatedAtUtc = now,
            });
        await DbContext.ResourceDeployments.InsertOneAsync(deployment);
        return deployment;
    }

    private static ResourceDeployment AdditionalDeployment(ResourceDeployment consumer) =>
        ResourceDeploymentFactory.Create(
            consumer.TenantId,
            ResourceTypeId.Create(consumer.ResourceType),
            consumer.ResourceId,
            consumer.ResourceGroupId,
            consumer.IsolationScopeId,
            consumer.ResolvedPlacement with { RuntimeCellId = Id() },
            consumer.PlacementCapability,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = Id(),
                CreatedAtUtc = consumer.CreatedAtUtc,
            });

    private static SecretMetadata Metadata(object? outcome) => SecretMetadata.From(Assert.IsType<Secret>(outcome));

    private static void AssertError<T>(object? outcome)
        where T : notnull => Assert.IsType<T>(outcome);

    private SecretUserCommands Commands => new(Services, Data.User);

    private Task<object?> CreateAsync(
        string tenantId,
        string groupId,
        string scopeId,
        string name,
        Dictionary<string, string> values) => Commands.CreateAsync(tenantId, groupId, scopeId, name, values);

    private Task<object?> RotateAsync(
        string tenantId,
        string id,
        long expectedVersion,
        Dictionary<string, string> values) => Commands.SupplyAsync(tenantId, id, expectedVersion, values);

    private Task<object?> BindAsync(
        string tenantId,
        string id,
        string webServiceId,
        params (string Key, string Name)[] mappings) => Commands.BindAsync(tenantId, id, webServiceId, mappings);

    private Task<object?> DetachAsync(
        string tenantId,
        string id,
        string bindingId) => Commands.RemoveBindingAsync(tenantId, id, bindingId);

    private Task<object?> DeleteAsync(string tenantId, string id) => Commands.DeleteAsync(tenantId, id);

    private async Task<SecretUsage[]> UsageAsync(Secret secret, CancellationToken ct)
    {
        var handler = new GetSecretUsageHandler(
            Services.GetRequiredService<LoadSecretById>(),
            Services.GetRequiredService<LoadResourceDeploymentSet>(),
            Services.GetRequiredService<IGitOpsMutations>(),
            Services.GetRequiredService<SecretBindingConsumerCatalog>());
        return Assert.IsType<SecretUsage[]>(
            (await handler.HandleAsync(new GetSecretUsageRequest(secret.Id, secret.TenantId), ct)).Value);
    }
}
