// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.ASP.Helpers;
using Pole.Features.Events.Abstractions;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Projections;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Features.Secrets.Primitives;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Secrets.Tests;

public sealed class SecretTests
{
    private static Secret NewSecret() => SecretFactory.Create(
        "secret",
        "tenant",
        "group",
        "scope",
        "Name",
        "purpose",
        ["password", "user"],
        DateTime.UtcNow);

    private static SecretBinding Binding(string id, string consumer) => SecretBinding.Create(
        id,
        "pole/web-service",
        consumer,
        new AllSecretDeployments(),
        new Dictionary<string, string>
        {
            ["password"] = "PASSWORD",
        });

    [Theory]
    [InlineData(ManagedSecretSharing.OwnerOnly)]
    [InlineData(ManagedSecretSharing.Shareable)]
    public void Managed_sharing_policy_and_purpose_round_trip_and_control_imperative_and_declarative_bindings(
        ManagedSecretSharing sharing)
    {
        var source = NewSecret();
        var owner = Binding("owner", "database");
        var secret = SecretFactory.CreateManaged(
            source.Id,
            source.TenantId,
            source.ResourceGroupId,
            source.IsolationScopeId,
            source.Name,
            "Free-text description",
            source.KeyNames,
            owner,
            "bucket:stable-id",
            KubernetesSecretType.Opaque,
            sharing,
            source.CreatedAtUtc);
        var stored = BsonSerializer.Deserialize<Secret>(secret.ToBson());
        var management = Assert.IsType<ProviderManagedSecret>(stored.Management);
        Assert.Equal("bucket:stable-id", management.Purpose);
        Assert.Equal(sharing, management.Sharing);
        Assert.Equal(sharing.ToString(), SecretMetadata.From(stored).ManagedBy!.SharingPolicy);
        Assert.Equal("Free-text description", stored.Purpose);
        Assert.True(stored.AllowsBinding(owner));
        var consumer = Binding("consumer", "application");
        if (sharing == ManagedSecretSharing.OwnerOnly)
        {
            Assert.False(stored.AllowsBinding(consumer));
            Assert.Throws<InvalidOperationException>(() => stored.Bind(consumer, DateTime.UtcNow));
            Assert.IsType<SecretBindingSharingDenied>(stored.AddBinding(consumer, DateTime.UtcNow).Value);
            Assert.IsType<SecretBindingSharingDenied>(
                stored.MapBindingKeys(owner.Id, owner.KeyMappings, DateTime.UtcNow).Value);
        }
        else
        {
            Assert.True(stored.AllowsBinding(consumer));
            Assert.Equal(2, stored.Bind(consumer, DateTime.UtcNow).Bindings.Length);
            Assert.IsType<Secret>(stored.AddBinding(consumer, DateTime.UtcNow).Value);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bucket:with space")]
    [InlineData("bucket/unstable")]
    public void Managed_purpose_rejects_blank_or_unstable_identifiers(string purpose) =>
        Assert.Throws<ArgumentException>(() => ProviderManagedSecret.RequirePurpose(purpose));

    [Fact]
    public void Binding_usage_is_explicit_and_persisted()
    {
        var binding = Binding("binding", "consumer");
        Assert.Equal(SecretBindingUsage.Runtime, binding.Usage);
        var bootstrap = binding with { Usage = SecretBindingUsage.Bootstrap };
        var roundTrip = BsonSerializer.Deserialize<SecretBinding>(bootstrap.ToBson());
        Assert.Equal(bootstrap.Usage, roundTrip.Usage);
    }

    [Fact]
    public async Task One_recovery_pass_can_release_independent_consumers_without_reusing_the_old_reference_fence()
    {
        SecretBinding Retained(string id) => SecretBinding
            .Create(id, "pole/web-service", id, new AllSecretDeployments(), [])
            .RequireKeysThroughRollout(["password"])
            .RequireKeysThroughRollout(["user"]);

        var current = NewSecret().Bind(Retained("first"), DateTime.UtcNow).Bind(Retained("second"), DateTime.UtcNow);
        var originalFence = current.ReferenceFence;
        var reconciler = new SecretKeyRetirementReconciler(
            (
                _, _,
                _) => Task.FromResult<Secret?>(current),
            (
                _, _,
                revision, fence,
                binding, _,
                _) =>
            {
                if (revision != current.Revision || fence != current.ReferenceFence)
                    return Task.FromResult(false);
                current = current.ReleaseRetainedKeys(binding);
                return Task.FromResult(true);
            },
            [new ConfirmedRolloutObserver()]);
        await reconciler.ReconcileAsync(current.TenantId, current.Id);
        Assert.All(current.Bindings, binding => Assert.Empty(binding.Pins.Retained));
        Assert.Equal(originalFence + 2, current.ReferenceFence);
    }

    [Fact]
    public void Declaration_metadata_preserves_values_and_rejects_keys_protected_by_old_rollouts()
    {
        var binding = SecretBinding.Create("binding", "pole/web-service", "consumer", new AllSecretDeployments(), [])
            .RequireKeysThroughRollout(["password"])
            .RequireKeysThroughRollout(["user"]);
        var secret = NewSecret().Bind(binding, DateTime.UtcNow);
        Assert.Equal(
            [new SecretKeyUse("password", binding.Name)],
            Assert.IsType<SecretKeysInUse>(secret.UpdateDeclaredMetadata("changed", ["user"], DateTime.UtcNow).Value)
                .Uses
                .ToArray());
        Assert.Throws<InvalidOperationException>(() => secret.Rotate(["user"], DateTime.UtcNow));
        var released = secret.ReleaseRetainedKeys(binding.Id);
        var updated = Assert.IsType<Secret>(
            released.UpdateDeclaredMetadata("changed", ["user"], DateTime.UtcNow).Value);
        Assert.Equal(secret.CurrentVersion, updated.CurrentVersion);
        Assert.Equal(secret.Revision + 1, updated.Revision);
        Assert.Equal(secret.ReferenceFence + 1, updated.ReferenceFence);
        Assert.Same(updated, updated.UpdateDeclaredMetadata("changed", ["user"], DateTime.UtcNow).Value);
    }

    [Fact]
    public void Declarative_binding_updates_preserve_required_and_retained_aliases_and_return_typed_conflicts()
    {
        var binding = (Binding("a", "one") with
            {
                KeyMappings = Binding("a", "one").KeyMappings.Add("user", "USER"),
            }).RequireKeysThroughRollout(["password"])
            .RequireKeysThroughRollout(["user"]);
        var secret = NewSecret().Bind(binding, DateTime.UtcNow);
        var changed = binding.KeyMappings.SetItem("password", "NEW");
        var rejected = Assert.IsType<SecretBindingKeysInUse>(
            secret.MapBindingKeys(binding.Id, changed, DateTime.UtcNow).Value);
        Assert.Equal(["password"], rejected.Keys.ToArray());
        Assert.Same(secret, secret.MapBindingKeys(binding.Id, binding.KeyMappings, DateTime.UtcNow).Value);
        var released = secret.ReleaseRetainedKeys(binding.Id);
        var updated = Assert.IsType<Secret>(released.MapBindingKeys(binding.Id, changed, DateTime.UtcNow).Value);
        Assert.Equal(binding.Consumer, Assert.Single(updated.Bindings).Consumer);
        Assert.Equal("NEW", Assert.Single(updated.Bindings).KeyMappings["password"]);
        Assert.Equal(["user"], Assert.Single(updated.Bindings).Pins.Required.ToArray());
        Assert.Empty(Assert.Single(updated.Bindings).Pins.Retained);
    }

    [Fact]
    public void Binding_declaration_failures_carry_the_conflicting_consumer_keys_or_limit()
    {
        var now = DateTime.UtcNow;
        var bound = NewSecret().Bind(Binding("existing", "consumer"), now);
        var duplicate
            = Assert.IsType<SecretBindingConsumerConflict>(bound.AddBinding(Binding("other", "consumer"), now).Value);
        Assert.Equal(new SecretConsumerIdentity("pole/web-service", "consumer"), duplicate.Consumer);

        var unknown = Binding("other", "other") with
        {
            KeyMappings = ImmutableDictionary<string, string>.Empty.Add("missing", "MISSING"),
        };
        Assert.Equal(
            ["missing"],
            Assert.IsType<UnknownSecretBindingKeys>(bound.AddBinding(unknown, now).Value).Keys.ToArray());

        var full = NewSecret() with
        {
            Bindings = Enumerable.Range(0, Secret.MaximumBindings)
                .Select(index => Binding(index.ToString(), index.ToString()))
                .ToImmutableArray(),
        };
        Assert.Equal(
            Secret.MaximumBindings,
            Assert.IsType<SecretBindingCapacityExceeded>(full.AddBinding(Binding("extra", "extra"), now).Value)
                .Maximum);
    }

    [Fact]
    public void A_generated_binding_name_can_be_replaced_once_and_a_chosen_name_stays()
    {
        var now = DateTime.UtcNow;
        var bound = NewSecret().Bind(Binding("a", "one"), now).Bind(Binding("b", "two"), now);
        Assert.All(bound.Bindings, binding => Assert.True(binding.HasGeneratedName));

        var named = bound.NameBinding("a", "database-access", now);
        Assert.Equal(["database-access", "b"], named.Bindings.Select(binding => binding.Name));
        Assert.Equal(bound.Revision + 1, named.Revision);
        Assert.Equal(bound.Bindings[0] with { Name = "database-access" }, named.Bindings[0]);

        Assert.Throws<InvalidOperationException>(() => named.NameBinding("a", "renamed", now));
        Assert.Throws<InvalidOperationException>(() => named.NameBinding("b", "database-access", now));
    }

    [Fact]
    public void A_binding_name_is_used_once_in_a_secret()
    {
        var now = DateTime.UtcNow;
        var bound = NewSecret().Bind(Binding("a", "one") with { Name = "database-access" }, now);
        var other = Binding("b", "two") with { Name = "database-access" };

        Assert.Equal("database-access", Assert.IsType<SecretBindingNameTaken>(bound.AddBinding(other, now).Value).Name);
        Assert.Throws<InvalidOperationException>(() => bound.Bind(other, now));
    }

    [Fact]
    public void Mapped_and_pinned_keys_are_reported_with_the_binding_that_needs_them()
    {
        var now = DateTime.UtcNow;
        var pinned = SecretBinding.Create("b", "pole/web-service", "two", new AllSecretDeployments(), []) with
        {
            Name = "worker-access",
        };
        var secret = NewSecret()
            .Bind(Binding("a", "one") with { Name = "database-access" }, now)
            .Bind(pinned.RequireKeys(["password", "user"]), now);

        Assert.Empty(secret.KeysInUseWithout(["user", "password", "other"]));
        Assert.Equal(
            [
                new SecretKeyUse("password", "database-access"),
                new SecretKeyUse("password", "worker-access"),
                new SecretKeyUse("user", "worker-access"),
            ],
            secret.KeysInUseWithout(["other"]).ToArray());
    }

    [Fact]
    public void A_key_that_is_added_has_no_value_until_the_next_rotation()
    {
        var now = DateTime.UtcNow;
        var configured = Assert.IsType<Secret>(
            NewSecret().UpdateDeclaredMetadata("purpose", ["password", "token", "user"], now).Value);
        Assert.True(configured.HasValue("password"));
        Assert.False(configured.HasValue("token"));

        Assert.True(configured.Rotate(["password", "token", "user"], now).HasValue("token"));
        var replaced = configured.Rotate(["user", "token"], now);
        Assert.Equal(["token", "user"], replaced.KeyNames.ToArray());
        Assert.False(replaced.HasValue("password"));
    }

    [Fact]
    public void Consecutive_reference_changes_retain_all_earlier_keys_until_release()
    {
        var binding = SecretBinding.Create("a", "pole/web-service", "one", new AllSecretDeployments(), [])
            .RequireKeysThroughRollout(["first"])
            .RequireKeysThroughRollout(["second"])
            .RequireKeysThroughRollout(
            [
                "third",
            ]);
        Assert.Equal(["first", "second"], binding.Pins.Retained.ToArray());
        Assert.Equal(["third"], binding.Pins.Required.ToArray());
        Assert.Equal(["first", "second"], binding.RequireKeys([]).Pins.Retained.ToArray());
        Assert.Equal(["second", "third"], binding.RequireKeysThroughRollout(["first"]).Pins.Retained.ToArray());
    }

    [Fact]
    public void RotationPreservesBindingsAndDoesNotMutatePreviousVersion()
    {
        var old = NewSecret().Bind(Binding("a", "one"), DateTime.UtcNow).Bind(Binding("b", "two"), DateTime.UtcNow);
        var rotated = old.Rotate(["password", "user", "token"], DateTime.UtcNow);
        Assert.Equal(1, old.CurrentVersion);
        Assert.Equal(2, rotated.CurrentVersion);
        Assert.Equal(2, rotated.Bindings.Length);
        Assert.Throws<InvalidOperationException>(() => old.Rotate(["user"], DateTime.UtcNow));

        var detached = rotated.Detach("a", DateTime.UtcNow);
        Assert.Equal("two", Assert.Single(detached.Bindings).Consumer.ResourceId);
        Assert.Equal(2, rotated.Bindings.Length);
    }

    [Fact]
    public void BindingRejectsDuplicateConsumerUnknownKeysAndAmbiguousSelection()
    {
        var secret = NewSecret().Bind(Binding("a", "one"), DateTime.UtcNow);
        Assert.Throws<InvalidOperationException>(() => secret.Bind(Binding("b", "one"), DateTime.UtcNow));
        Assert.Throws<ArgumentException>(() => new SelectedSecretDeployments([]));
        Assert.Throws<InvalidOperationException>(() => secret.Bind(
            Binding("b", "two") with
            {
                KeyMappings = ImmutableDictionary<string, string>.Empty.Add("missing", "X"),
            },
            DateTime.UtcNow));
    }

    [Fact]
    public void MetadataAndEventsHaveNoValueMaterialAndBodiesHaveRedactedDiagnostics()
    {
        var metadata = JsonSerializer.Serialize(SecretMetadata.From(NewSecret()));
        var evt = JsonSerializer.Serialize(
            new SecretChangedEvent("id", "group", 2, 3, new SecretRotated(), "Name", EventCore.Create("tenant")));
        foreach (var json in new[] { metadata, evt })
        {
            Assert.DoesNotContain("Ciphertext", json);
            Assert.DoesNotContain("WrappedDataEncryptionKey", json);
            Assert.DoesNotContain("Values", json);
        }

        var body = new RotateSecretBody(
            1,
            new Dictionary<string, string>
            {
                ["password"] = "synthetic-sensitive-value",
            });
        Assert.DoesNotContain("synthetic-sensitive-value", body.ToString());
        Assert.DoesNotContain(
            "synthetic-sensitive-value",
            new RotateSecretRequest(
                ObjectId.GenerateNewId().ToString(),
                body,
                "tenant",
                new CurrentUser("test-user", null)).ToString());
    }

    [Fact]
    public void ValidatorsRejectBadShapesWithoutEchoingValues()
    {
        var id = ObjectId.GenerateNewId().ToString();
        var validator = new RotateSecretValidator();
        var bad = new RotateSecretRequest(
            id,
            new RotateSecretBody(
                0,
                new Dictionary<string, string>
                {
                    ["invalid/key"] = "synthetic-sensitive-value",
                }),
            id,
            new CurrentUser("test-user", null));
        var errors = validator.Validate(bad);
        Assert.False(errors.IsValid);
        Assert.DoesNotContain("synthetic-sensitive-value", string.Join(" ", errors.Errors.Select(x => x.ErrorMessage)));
        Assert.False(
            new BindSecretValidator().Validate(
                    new BindSecretRequest(
                        id,
                        new BindSecretBody("pole/web-service", id, true, [id], new Dictionary<string, string>()),
                        id,
                        new CurrentUser("test-user", null)))
                .IsValid);
        Assert.True(
            validator.Validate(
                    new RotateSecretRequest(
                        id,
                        new RotateSecretBody(
                            1,
                            new Dictionary<string, string>
                            {
                                ["password"] = "value",
                            }),
                        id,
                        new CurrentUser("test-user", null)))
                .IsValid);
    }

    [Fact]
    public void DeploymentSelectionRejectsCaseAliasesOfTheSameIdentity()
    {
        const string id = "507f1f77bcf86cd799439011";
        var request = new BindSecretRequest(
            id,
            new BindSecretBody("pole/web-service", id, false, [id, id.ToUpperInvariant()]),
            id,
            new CurrentUser("test-user", null));
        Assert.False(new BindSecretValidator().Validate(request).IsValid);
    }

    [Fact]
    public void FactoriesOwnDefaultsAndCollections()
    {
        var keys = new[] { "password", "user" };
        var mappings = new Dictionary<string, string>
        {
            ["password"] = "PASSWORD",
        };
        var ids = new[] { "deployment" };
        var now = DateTime.UtcNow;
        var secret = SecretFactory.Create("s", "t", "g", "i", " Name ", " purpose ", keys, now);
        var binding = SecretBinding.Create(
            "b",
            "pole/web-service",
            "c",
            new SelectedSecretDeployments(ids.ToImmutableArray()),
            mappings);
        var bound = secret.Bind(binding, now);
        keys[0] = "missing";
        mappings["missing"] = "NEW";
        ids[0] = "other";
        Assert.Equal("Name", secret.Name);
        Assert.Equal("name", secret.NormalizedName);
        Assert.Equal(1, secret.CurrentVersion);
        Assert.Equal(1, secret.Revision);
        Assert.Equal(SecretLifecycle.Active, secret.Lifecycle);
        Assert.Contains("password", bound.KeyNames);
        Assert.False(Assert.Single(bound.Bindings).KeyMappings.ContainsKey("missing"));
        Assert.Equal("deployment", Assert.Single(((SelectedSecretDeployments)binding.Selection).DeploymentIds));
        var rotatedKeys = new[] { "password", "token" };
        var rotated = bound.Rotate(rotatedKeys, now);
        rotatedKeys[0] = "changed";
        Assert.Contains("password", rotated.KeyNames);
    }

    [Fact]
    public void MongoRoundTripPreservesSelectionVariantsAndImmutableCollections()
    {
        var selectedBinding = SecretBinding.Create(
            "selected",
            "pole/web-service",
            "two",
            new SelectedSecretDeployments(["deployment"]),
            new Dictionary<string, string>
            {
                ["user"] = "USER",
            });
        var original = NewSecret().Bind(Binding("all", "one"), DateTime.UtcNow).Bind(selectedBinding, DateTime.UtcNow);
        var restored = BsonSerializer.Deserialize<Secret>(original.ToBson());
        Assert.Equal<string>(original.KeyNames, restored.KeyNames);
        Assert.IsType<AllSecretDeployments>(restored.Bindings[0].Selection);
        var selected = Assert.IsType<SelectedSecretDeployments>(restored.Bindings[1].Selection);
        Assert.Equal("deployment", Assert.Single(selected.DeploymentIds));
        Assert.Equal("USER", restored.Bindings[1].KeyMappings["user"]);
        Assert.Throws<InvalidOperationException>(() => restored.Rotate(["password"], DateTime.UtcNow));
    }

    [Fact]
    public void Binding_submodels_round_trip_identity_and_all_key_pins()
    {
        var binding = Binding("binding", "consumer")
            .RequireKeysThroughRollout(["password"])
            .RequireKeysThroughRollout(["user"]);
        var restored = BsonSerializer.Deserialize<SecretBinding>(binding.ToBson());
        Assert.Equal(binding.Consumer, restored.Consumer);
        Assert.Equal(binding.Pins.Required.ToArray(), restored.Pins.Required.ToArray());
        Assert.Equal(binding.Pins.Retained.ToArray(), restored.Pins.Retained.ToArray());
        Assert.Equal(["password", "user"], restored.Pins.ProtectedKeys.Order().ToArray());
        Assert.Empty(Binding("fresh", "other").Pins.ProtectedKeys);
    }

    [Fact]
    public void EventJsonRoundTripPreservesEveryChangeVariant()
    {
        SecretChange[] changes =
        [
            new SecretCreated(),
            new SecretRotated(),
            new SecretMetadataUpdated(),
            new SecretDeletedChange(),
            new SecretBindingAdded("binding"),
            new SecretBindingRemoved("binding"),
        ];
        foreach (var change in changes)
        {
            var original = new SecretChangedEvent(
                "secret",
                "group",
                2,
                3,
                change,
                "database",
                EventCore.Create("tenant"));
            var restored = JsonSerializer.Deserialize<SecretChangedEvent>(
                JsonSerializer.Serialize(original, EventExtensions.SerializerOptions),
                EventExtensions.SerializerOptions);
            Assert.NotNull(restored);
            Assert.Equal(original, restored);
            Assert.Equal("database", restored.Name);
            Assert.Equal("tenant", restored.EventCore.TenantId);
            var json = JsonSerializer.Serialize(original, EventExtensions.SerializerOptions);
            using var payload = JsonDocument.Parse(json);
            Assert.Equal(
                new[] { "change", "eventCore", "name", "resourceGroupId", "revision", "secretId", "version" },
                payload.RootElement.EnumerateObject().Select(item => item.Name).Order().ToArray());
            Assert.DoesNotContain("ciphertext", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("values", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class ConfirmedRolloutObserver : ISecretConsumerRolloutObserver
    {
        public ResourceTypeId ResourceType => ResourceTypeId.Create("pole/web-service");

        public Task<SecretConsumerRolloutOutcome> ObserveAsync(
            string tenantId,
            string consumerId,
            CancellationToken ct) => Task.FromResult<SecretConsumerRolloutOutcome>(
            new SecretConsumerRolloutConfirmed([new SecretConsumerDeploymentProof("placement-" + consumerId, 1, 1)]));
    }
}
