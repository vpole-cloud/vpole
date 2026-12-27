// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Bindings;

/// <summary>The steps that every change of a binding shares. They run in the caller's transaction.</summary>
internal sealed class SecretBindingWrites(
    IMongoCollection<Secret> secrets,
    FenceRegisteredResource fenceConsumer,
    AdmitResourceScopeReference admitScope,
    AdmitResourceDeploymentReferences admitDeployments,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    SecretBindingConsumerCatalog consumers,
    StoreSecretChange publish
)
{
    /// <summary>
    ///     The consumer of the binding when it may use the Secret: it exists and runs in the Secret's isolation scope, or
    ///     its type may get a Secret before it runs anywhere.
    /// </summary>
    public async Task<RegisteredResource?> AdmitAsync(
        Secret secret,
        SecretBinding binding,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var type = ResourceTypeId.Create(binding.Consumer.ResourceType);
        if (await fenceConsumer(
                new FenceRegisteredResourceRequest(secret.TenantId, type, binding.Consumer.ResourceId),
                session,
                cancellationToken) is not { } consumer || await admitScope(
                new AdmitResourceScopeReferenceRequest(
                    TenantId: secret.TenantId,
                    ResourceGroupId: secret.ResourceGroupId,
                    IsolationScopeId: secret.IsolationScopeId,
                    Consumer: new ResourceScopeConsumerReference(type, binding.Consumer.ResourceId)),
                session: session,
                cancellationToken: cancellationToken) is ResourceScopeReferenceUnavailable)
            return null;

        return consumers.AllowsBeforePlacement(type) || await admitDeployments(
            new AdmitResourceDeploymentReferencesRequest(
                TenantId: secret.TenantId,
                ResourceGroupId: secret.ResourceGroupId,
                IsolationScopeId: secret.IsolationScopeId,
                ConsumerType: type,
                ConsumerId: binding.Consumer.ResourceId,
                AllDeployments: binding.Selection is AllSecretDeployments,
                DeploymentIds: binding.Selection is SelectedSecretDeployments selected
                    ? selected.DeploymentIds.ToArray()
                    : []),
            session: session,
            cancellationToken: cancellationToken) is not ResourceDeploymentReferenceUnavailable
            ? consumer
            : null;
    }

    /// <summary>The consumer of an existing binding, or null when it is no longer registered.</summary>
    public async Task<RegisteredResource?> ConsumerAsync(
        Secret secret,
        SecretBinding binding,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => (await loadRegistration(
        new LoadRegisteredResourceRequest(
            secret.TenantId,
            ResourceTypeId.Create(binding.Consumer.ResourceType),
            binding.Consumer.ResourceId),
        session,
        cancellationToken))?.Resource;

    public async Task StoreAsync(
        Secret updated,
        SecretChange change,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        await secrets.ReplaceOneAsync(
            session,
            SecretFilters.Identity(updated.TenantId, updated.Id),
            updated,
            cancellationToken: cancellationToken);
        await publish(session, updated, change, cancellationToken);
    }
}
