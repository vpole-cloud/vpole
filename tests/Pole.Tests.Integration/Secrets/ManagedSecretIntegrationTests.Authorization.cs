// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Managed;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

public sealed partial class ManagedSecretIntegrationTests
{
    /// <summary>
    ///     The pipeline requires the managed-binding permission in the Secret's group (see
    ///     <c>SecretsReadScopeContractTests</c>); once authorized, the handler binds a provider-managed credential like
    ///     an ordinary Secret.
    /// </summary>
    [Fact]
    public async Task An_authorized_caller_binds_a_provider_managed_credential_to_another_consumer()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var managed = await BoundManagedCredential(group);
        var consumer = new ManagedSecretOwner("pole/web-service", Id(), ManagedSecretPurposes.Credentials);
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            await StageConsumer(group, consumer, session);
            await session.CommitTransactionAsync();
        }

        var result = (await Mediator.Send(Bind(group.TenantId, managed.Id, consumer))).AssertSuccess();

        Assert.IsType<SecretMetadata>(result.Value);
        var stored = await Services.GetRequiredService<LoadSecretById>()(group.TenantId, managed.Id, default);
        Assert.Equal(2, stored!.Bindings.Length);
    }

    private BindSecretRequest Bind(
        string tenantId,
        string secretId,
        ManagedSecretOwner consumer) => new(
        secretId,
        new BindSecretBody(consumer.ResourceType, consumer.ResourceId, true, []),
        tenantId,
        Data.User);

    private async Task<Secret> BoundManagedCredential(ResourceGroup group)
    {
        var owner = new ManagedSecretOwner("pole/postgresql", Id(), ManagedSecretPurposes.Credentials);
        var prepared = Assert.IsType<PreparedManagedSecret>(
            (await Services.GetRequiredService<PrepareManagedSecret>()(
                new PrepareManagedSecretRequest(
                    TenantId: group.TenantId,
                    SecretId: Id(),
                    Owner: owner,
                    Name: "administrator-credentials",
                    Version: 1,
                    Values: new Dictionary<string, string> { ["password"] = "private-value" },
                    KubernetesType: ManagedSecretKubernetesType.Opaque,
                    ManagedSecretSharingPolicy.Shareable),
                ct: default)).Value);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var deployment = await StageConsumer(group, owner, session);
        Assert.IsType<ManagedSecretMutationSucceeded>(
            (await Services.GetRequiredService<CreateBoundManagedSecret>()(
                new CreateBoundManagedSecretRequest(
                    Prepared: prepared,
                    ResourceGroupId: group.Id,
                    IsolationScopeId: group.DefaultIsolationScopeId,
                    DeploymentId: deployment.Id),
                session: session,
                ct: default)).Value);
        await session.CommitTransactionAsync();
        return Assert.IsType<Secret>(
            await Services.GetRequiredService<LoadManagedSecret>()(group.TenantId, owner, default));
    }
}
