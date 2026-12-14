// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Managed;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

public sealed partial class ManagedSecretIntegrationTests
{
    [Fact]
    public async Task Bootstrap_copies_only_granted_key_once_and_ignores_later_source_rotation()
    {
        var request = await PrepareBootstrapAsync(SecretBindingUsage.Bootstrap);
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            var plan = Assert.IsType<BootstrapSecretReady>(
                (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
            Assert.DoesNotContain("initial-private-value", plan.ToString());
            Assert.IsType<BootstrapSecretInitialized>(
                (await Services.GetRequiredService<CreateBootstrapSecret>()(plan, session, default)).Value);
            await session.CommitTransactionAsync();
        }

        Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistRotatedSecret>()(
                request.TenantId,
                request.Source.SecretId,
                1,
                new Dictionary<string, string> { ["password"] = "later-private-value" },
                Data.Actor,
                default)).Value);
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            var repeated = Assert.IsType<BootstrapSecretInitialized>(
                (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
            Assert.Equal(request.CredentialId, repeated.CredentialId);
            await session.CommitTransactionAsync();
        }

        var owned = Assert.IsType<ManagedSecretValues>(
            (await Services.GetRequiredService<ReadManagedSecret>()(request.TenantId, request.Owner, default)).Value);
        Assert.Equal("initial-private-value", owned.Values["password"]);
        Assert.Equal("database-user", owned.Values["username"]);
        Assert.Equal(1, owned.Version);
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<SecretVersion>("SecretVersions")
                .CountDocumentsAsync(item => item.SecretId == request.CredentialId));
    }

    [Theory]
    [InlineData(SecretBindingUsage.Runtime)]
    [InlineData(SecretBindingUsage.Bootstrap)]
    public async Task Bootstrap_requires_specific_grant_and_current_tenant(SecretBindingUsage usage)
    {
        var request = await PrepareBootstrapAsync(usage);
        if (usage == SecretBindingUsage.Bootstrap)
            request = request with { TenantId = Id() };
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var rejected = Assert.IsType<BootstrapSecretUnavailable>(
            (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
        Assert.Equal(ConsumerSecretReferenceError.SecretBindingUnavailable, rejected.Reason);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task Bootstrap_rejects_changed_source_and_rolls_back_created_credential_on_abort()
    {
        var request = await PrepareBootstrapAsync(SecretBindingUsage.Bootstrap);
        BootstrapSecretReady plan;
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            plan = Assert.IsType<BootstrapSecretReady>(
                (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
            await session.AbortTransactionAsync();
        }

        Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistRotatedSecret>()(
                request.TenantId,
                request.Source.SecretId,
                1,
                new Dictionary<string, string> { ["password"] = "concurrent-value" },
                Data.Actor,
                default)).Value);
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<BootstrapSecretChanged>(
                (await Services.GetRequiredService<CreateBootstrapSecret>()(plan, session, default)).Value);
            var refreshed = Assert.IsType<BootstrapSecretReady>(
                (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
            Assert.IsType<BootstrapSecretInitialized>(
                (await Services.GetRequiredService<CreateBootstrapSecret>()(refreshed, session, default)).Value);
            await session.AbortTransactionAsync();
        }

        Assert.Null(await Services.GetRequiredService<LoadManagedSecret>()(request.TenantId, request.Owner, default));
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<SecretVersion>("SecretVersions")
                .CountDocumentsAsync(item => item.SecretId == request.CredentialId));
    }

    [Fact]
    public async Task Owner_only_credentials_cannot_be_copied_through_a_bootstrap_grant()
    {
        var request = await PrepareBootstrapAsync(SecretBindingUsage.Bootstrap);
        var secrets = Services.GetRequiredService<IMongoCollection<Secret>>();
        var source = await secrets.Find(item => item.Id == request.Source.SecretId).SingleAsync();
        await secrets.ReplaceOneAsync(
            item => item.Id == source.Id,
            source with
            {
                Management = new ProviderManagedSecret(
                    request.Owner.ResourceType,
                    request.Owner.ResourceId,
                    "admin",
                    source.Bindings[0].Id,
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.OwnerOnly),
            });
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<BootstrapSecretUnavailable>(
            (await Services.GetRequiredService<ReadBootstrapSecret>()(request, session, default)).Value);
        await session.AbortTransactionAsync();
        Assert.Null(await Services.GetRequiredService<LoadManagedSecret>()(request.TenantId, request.Owner, default));
    }

    private async Task<BootstrapSecretRequest> PrepareBootstrapAsync(SecretBindingUsage usage)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var owner = new ManagedSecretOwner("pole/postgresql", Id(), ManagedSecretPurposes.Credentials);
        string deploymentId;
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            deploymentId = (await StageConsumer(group, owner, session)).Id;
            await session.CommitTransactionAsync();
        }

        var source = Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistCreatedSecret>()(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "bootstrap-input",
                "test",
                new Dictionary<string, string> { ["password"] = "initial-private-value" },
                Data.Actor,
                default)).Value);
        var binding = SecretBinding.Create(
            Id(),
            owner.ResourceType,
            owner.ResourceId,
            new AllSecretDeployments(),
            new Dictionary<string, string> { ["password"] = "password" },
            usage);
        Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistSecretBinding>()(
                group.TenantId,
                source.Id,
                binding,
                new SecretBindingAuthority(ProviderManagedSecrets: true),
                Data.Actor,
                default))
            .Value);
        return new BootstrapSecretRequest(
            group.TenantId,
            owner,
            new BootstrapSecretSource(source.Id, "password"),
            new BootstrapSecretPlacement(group.Id, group.DefaultIsolationScopeId, deploymentId),
            Id(),
            "owned-credentials",
            "database-user");
    }
}
