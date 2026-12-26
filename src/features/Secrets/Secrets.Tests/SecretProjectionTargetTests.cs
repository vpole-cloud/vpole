// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Projections;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Domain;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Secrets.Tests;

public sealed class SecretProjectionTargetTests
{
    [Fact]
    public async Task Delayed_old_write_cannot_overwrite_renewed_owner_and_metadata_drift_is_repaired()
    {
        using var fixture = new Fixture();
        var old = fixture.Projection;
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(old, fixture.Manifest("old"), default)).Value);
        var gate = fixture.Api.Gate(request => request.Is("update", "secrets"));
        var delayed = fixture.Target.ApplyAsync(old, fixture.Manifest("old-delayed"), default);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Secret = fixture.Secret.Rotate(["password"], DateTime.UtcNow);
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("new"), default)).Value);
        gate.Release();
        Assert.IsType<SecretProjectionConcurrentWrite>((await delayed).Value);
        Assert.Equal("new", Encoding.UTF8.GetString(fixture.Current!.Data["password"]));
        Assert.IsType<SecretProjectionDesiredStateChanged>(
            (await fixture.Target.ApplyAsync(old, fixture.Manifest("stale"), default)).Value);
        fixture.Modify(secret => secret.Metadata.Annotations["vpole.cloud/secret-revision"] = "999999999");
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("repaired"), default)).Value);
        Assert.Equal(
            fixture.Secret.Revision.ToString(),
            fixture.Current!.Metadata.Annotations["vpole.cloud/secret-revision"]);
    }

    [Fact]
    public async Task Rotation_drift_and_recreation_are_repaired_and_revocation_deletes_the_projection()
    {
        using var fixture = new Fixture();
        fixture.Secret = SecretFactory.CreateManaged(
            "secret",
            "tenant",
            "group",
            "scope",
            "credentials",
            "test",
            ["username", "password"],
            fixture.Binding,
            "credentials",
            KubernetesSecretType.BasicAuthentication,
            ManagedSecretSharing.Shareable,
            DateTime.UtcNow);

        async Task Apply(string password) => Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(
                fixture.Projection,
                _ => Task.FromResult<SecretProjectionManifestOutcome>(
                    SecretProjectionManifest.Create(
                        fixture.Projection,
                        fixture.Binding,
                        new Dictionary<string, string> { ["username"] = "user", ["password"] = password })),
                default)).Value);

        await Apply("initial");
        var initial = fixture.Current!;
        fixture.Secret = fixture.Secret.Rotate(["username", "password"], DateTime.UtcNow);
        await Apply("rotated");
        var rotated = fixture.Current!;
        // Values drift under unchanged metadata, so only a full write repairs them.
        fixture.Modify(secret => secret.Data["password"] = "drifted"u8.ToArray());
        await Apply("rotated");
        var dataRepaired = fixture.Current!;
        fixture.Modify(secret => secret.Metadata.Annotations["vpole.cloud/secret-revision"] = "999999999");
        await Apply("rotated");
        var repaired = fixture.Current!;
        fixture.Api.Delete<V1Secret>(repaired.Metadata.NamespaceProperty, repaired.Metadata.Name);
        await Apply("rotated");
        var recreated = fixture.Current!;
        var revision = fixture.Secret.Revision.ToString();
        fixture.Secret = fixture.Secret.Detach(fixture.Binding.Id, DateTime.UtcNow);
        var revoked = await fixture.Target.DeleteAsync(fixture.Projection, default);

        Assert.Equal("kubernetes.io/basic-auth", initial.Type);
        Assert.Equal("initial", Encoding.UTF8.GetString(initial.Data["password"]));
        Assert.Equal(initial.Metadata.Uid, rotated.Metadata.Uid);
        Assert.Equal("rotated", Encoding.UTF8.GetString(rotated.Data["password"]));
        Assert.Equal("rotated", Encoding.UTF8.GetString(dataRepaired.Data["password"]));
        Assert.Equal("rotated", Encoding.UTF8.GetString(repaired.Data["password"]));
        Assert.Equal(revision, repaired.Metadata.Annotations["vpole.cloud/secret-revision"]);
        Assert.NotEqual(initial.Metadata.Uid, recreated.Metadata.Uid);
        Assert.Equal("rotated", Encoding.UTF8.GetString(recreated.Data["password"]));
        Assert.IsType<SecretProjectionTargetSucceeded>(revoked.Value);
        Assert.Null(fixture.Current);
    }

    [Fact]
    public async Task Cleanup_preserves_current_binding_and_revoked_delete_uses_uid_and_resource_version()
    {
        using var fixture = new Fixture();
        var old = fixture.Projection;
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(old, fixture.Manifest("value"), default)).Value);
        Assert.IsType<SecretProjectionTargetSucceeded>((await fixture.Target.DeleteAsync(old, default)).Value);
        Assert.DoesNotContain(fixture.Api.Requests, request => request.Verb == "delete");
        var projected = fixture.Current!;
        fixture.Secret = fixture.Secret.Detach(fixture.Binding.Id, DateTime.UtcNow);
        Assert.IsType<SecretProjectionTargetSucceeded>((await fixture.Target.DeleteAsync(old, default)).Value);
        var preconditions
            = Assert.Single(fixture.Api.Requests, request => request.Verb == "delete").Json!["preconditions"]!;
        Assert.Equal(projected.Metadata.Uid, preconditions["uid"]!.GetValue<string>());
        Assert.Equal(projected.Metadata.ResourceVersion, preconditions["resourceVersion"]!.GetValue<string>());
        Assert.Null(fixture.Current);
    }

    [Fact]
    public async Task Sdk_exception_body_is_discarded_but_provider_bug_propagates()
    {
        using var fixture = new Fixture();
        fixture.Api.Fail(
            request => request.Verb is "create" or "update",
            HttpStatusCode.BadRequest,
            int.MaxValue,
            "Secret data private-password is invalid.");
        var error = Assert.IsType<SecretProjectionRequestRejected>(
            (await fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("private-password"), default)).Value);
        Assert.DoesNotContain("private-password", error.ToString());
        fixture.Provider.Fail(
            "target",
            new DeploymentTargetUnavailableException("target", DeploymentTargetUnavailableReason.Disabled));
        Assert.IsType<SecretProjectionTargetDisabled>(
            (await fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("value"), default)).Value);
        fixture.Provider.Fail("target", new InvalidOperationException("provider-bug"));
        var bug = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("value"), default));
        Assert.Equal("provider-bug", bug.Message);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task Unusable_answer_is_a_target_failure_that_the_next_attempt_can_repair(string verb)
    {
        using var fixture = new Fixture();
        if (verb != "create")
            Assert.IsType<SecretProjectionTargetSucceeded>((await ApplyAsync("initial")).Value);
        var projection = fixture.Projection;
        if (verb == "delete")
            fixture.Secret = fixture.Secret.Detach(fixture.Binding.Id, DateTime.UtcNow);
        fixture.Api.Respond(request => request.Is(verb, "secrets"), HttpStatusCode.OK, "{ private-password");

        var failed = verb == "delete"
            ? await fixture.Target.DeleteAsync(projection, default)
            : await ApplyAsync("value");

        Assert.IsType<SecretProjectionTransportUnavailable>(failed.Value);
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (verb == "delete" ? await fixture.Target.DeleteAsync(projection, default) : await ApplyAsync("value"))
            .Value);

        Task<SecretProjectionTargetOutcome> ApplyAsync(string password) => fixture.Target.ApplyAsync(
            fixture.Projection,
            fixture.Manifest(password),
            default);
    }

    /// <summary>Stored values that cannot be read never become readable, so this is not a temporary target failure.</summary>
    [Fact]
    public async Task Unreadable_stored_values_propagate_instead_of_becoming_target_failure()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<JsonException>(() => fixture.Target.ApplyAsync(
            fixture.Projection,
            _ => throw new JsonException("stored values"),
            default));
        Assert.Null(fixture.Current);
    }

    [Fact]
    public async Task Foreign_ownership_and_failed_decryption_never_write_values()
    {
        using var fixture = new Fixture();
        var initial = await fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("initial"), default);
        Assert.IsType<SecretProjectionTargetSucceeded>(initial.Value);
        fixture.Modify(secret => secret.Metadata.Labels["vpole.cloud/tenant-id"] = "other-tenant");
        var prepared = false;

        Task<SecretProjectionManifestOutcome> Decrypt(CancellationToken ct)
        {
            prepared = true;
            return Task.FromResult<SecretProjectionManifestOutcome>(new SecretProjectionDecryptionUnavailable());
        }

        var rejected = await fixture.Target.ApplyAsync(fixture.Projection, Decrypt, default);
        Assert.IsType<SecretProjectionOwnershipConflict>(rejected.Value);
        Assert.False(prepared);
        var restored = fixture.Modify(secret =>
            secret.Metadata.Labels["vpole.cloud/tenant-id"] = fixture.Secret.TenantId);
        var failed = await fixture.Target.ApplyAsync(fixture.Projection, Decrypt, default);
        Assert.IsType<SecretProjectionDecryptionUnavailable>(failed.Value);
        Assert.True(prepared);
        Assert.Equal(restored.Metadata.ResourceVersion, fixture.Current!.Metadata.ResourceVersion);
        Assert.Equal("initial", Encoding.UTF8.GetString(fixture.Current.Data["password"]));
    }

    [Fact]
    public async Task Cleanup_preserves_a_new_binding_for_the_same_consumer()
    {
        using var fixture = new Fixture();
        var old = fixture.Projection;
        Assert.IsType<SecretProjectionTargetSucceeded>(
            (await fixture.Target.ApplyAsync(old, fixture.Manifest("value"), default)).Value);
        fixture.Secret = fixture.Secret
            .Detach(fixture.Binding.Id, DateTime.UtcNow)
            .Bind(fixture.Binding with { Id = "new-binding" }, DateTime.UtcNow);
        Assert.IsType<SecretProjectionTargetSucceeded>((await fixture.Target.DeleteAsync(old, default)).Value);
        Assert.DoesNotContain(fixture.Api.Requests, request => request.Verb == "delete");
        Assert.NotNull(fixture.Current);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        fixture.Provider.Fail("target", new OperationCanceledException(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("unused"), cancellation.Token));
    }

    [Fact]
    public async Task Storage_timeout_propagates_instead_of_becoming_target_failure()
    {
        using var fixture = new Fixture();
        fixture.StorageFailure = new TimeoutException("storage unavailable");
        var failure = await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Target.ApplyAsync(fixture.Projection, fixture.Manifest("unused"), default));
        Assert.Same(fixture.StorageFailure, failure);
        Assert.Null(fixture.Current);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Namespace = "namespace";
        public readonly FakeKubernetesApi Api;

        public readonly SecretBinding Binding = SecretBinding.Create(
            "binding",
            "pole/postgresql",
            "resource",
            new AllSecretDeployments(),
            []);

        public readonly FakeKubernetesClientProvider Provider = new();
        private readonly ServiceProvider services;
        public Secret Secret;
        public Exception? StorageFailure;

        public Fixture()
        {
            Secret = SecretFactory.Create(
                    "secret",
                    "tenant",
                    "group",
                    "scope",
                    "credentials",
                    "test",
                    ["password"],
                    DateTime.UtcNow)
                .Bind(Binding, DateTime.UtcNow);
            Api = Provider.Add("target", new FakeKubernetesApi().AddNamespace(Namespace));
            var collection = new ServiceCollection().AddSecretsFeature();
            collection.AddSingleton<IKubernetesClientProvider>(Provider);
            collection.AddSingleton<LoadSecretById>((
                _, _,
                _) => StorageFailure is null
                ? Task.FromResult<Secret?>(Secret)
                : Task.FromException<Secret?>(StorageFailure));
            collection.AddSingleton<LoadExactResourceDeploymentRuntimePlacement>((request, _) =>
                Task.FromResult<ResourceDeploymentRuntimePlacementDto?>(
                    new ResourceDeploymentRuntimePlacementDto(
                        "deployment",
                        "resource",
                        "cell",
                        "target",
                        Namespace,
                        1,
                        1,
                        null!,
                        ResourceDeploymentStatus.Pending,
                        ResourceDeploymentDesiredOperation.Apply,
                        "scope",
                        false)));
            services = collection.BuildServiceProvider();
        }

        public ISecretProjectionTarget Target => services.GetRequiredService<ISecretProjectionTarget>();

        public SecretProjection Projection =>
            SecretProjectionFactory.Create(Secret, Binding, "deployment", "cell", "target", Namespace);

        /// <summary>The projected Secret currently stored on the target.</summary>
        public V1Secret? Current => Api.List<V1Secret>(Namespace).SingleOrDefault();

        public void Dispose()
        {
            services.Dispose();
            Provider.Dispose();
            // Placement-aware projections must never fall back to the default target.
            Assert.Equal(0, Provider.DefaultRequests);
        }

        /// <summary>Changes the projected Secret as another actor on the cluster would.</summary>
        public V1Secret Modify(Action<V1Secret> change) => Api.Modify(Namespace, Current!.Metadata.Name, change)!;

        public Func<CancellationToken, Task<SecretProjectionManifestOutcome>> Manifest(string password) => _ =>
            Task.FromResult<SecretProjectionManifestOutcome>(
                SecretProjectionManifest.Create(
                    Projection,
                    Binding,
                    new Dictionary<string, string> { ["password"] = password }));
    }
}
