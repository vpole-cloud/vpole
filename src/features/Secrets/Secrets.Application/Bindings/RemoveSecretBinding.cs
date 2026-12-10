// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.References;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Bindings;

public delegate Task<RemoveSecretBindingResult> RemoveSecretBinding(
    string tenantId,
    string id,
    string bindingId,
    AuditActor actor,
    CancellationToken ct);

public union RemoveSecretBindingResult(
    Secret,
    SecretMissing,
    SecretManagedByProvider,
    SecretGitOwned);

public sealed record RemoveSecretBindingMutation(
    string TenantId,
    string SecretId,
    string BindingId,
    AuditActor Actor,
    DeclarationVersionToken? Expected,
    GitLifecycleAuthority? Authority
);

internal sealed class MongoRemoveSecretBinding(
    IMongoCollection<Secret> secrets,
    MongoRunTransaction transactions,
    StoreSecretChange publish,
    TimeProvider clock,
    IGitOpsMutations git,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<RemoveSecretBindingResult> InvokeAsync(
        string tenantId,
        string id,
        string bindingId,
        AuditActor actor,
        CancellationToken ct)
    {
        return transactions.InvokeOutcomeAsync<RemoveSecretBindingResult>(
            async (tx, token) =>
            {
                var result = await ExecuteAsync(
                    new RemoveSecretBindingMutation(
                        tenantId,
                        id,
                        SecretIdentity.ObjectId(bindingId),
                        actor,
                        null,
                        null),
                    tx.Session,
                    token);
                return result is Secret ? tx.Commit(result) : tx.Abort(result);
            },
            ct);
    }

    public async Task<RemoveSecretBindingResult> ExecuteAsync(
        RemoveSecretBindingMutation request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Secret binding removal requires a transaction.");

        var current = await secrets.Find(session, SecretFilters.Identity(request.TenantId, request.SecretId))
            .FirstOrDefaultAsync(ct);
        if (current is null)
            return new SecretMissing();
        if (request.Expected is { } expected && !SecretPlanningFence.Matches(current, expected))
            return new SecretGitOwned();
        if (!await git.AuthorizeAsync(
                new AuthorizeGitResourceMutationRequest(
                    request.TenantId,
                    "SecretBinding",
                    request.BindingId,
                    Lifecycle: request.Authority,
                    LifecycleEffect: request.Authority is null ? null : GitLifecycleMutationEffect.Remove),
                session,
                ct))
            return new SecretGitOwned();
        if (current.Management is ProviderManagedSecret owner && owner.BindingId == request.BindingId)
            return new SecretManagedByProvider();
        if (current.Bindings.All(item => item.Id != request.BindingId))
            return current;

        var detached = current.Detach(request.BindingId, clock.GetUtcNow().UtcDateTime);
        var replaced = await secrets.ReplaceOneAsync(
            session,
            SecretFilters.AtPlanningVersion(current),
            detached,
            cancellationToken: ct);
        if (replaced.ModifiedCount != 1)
            return new SecretGitOwned();
        await publish(session, detached, new SecretBindingRemoved(request.BindingId), ct);
        var binding = current.Bindings.Single(item => item.Id == request.BindingId);
        var consumer = await loadRegistration(
            new LoadRegisteredResourceRequest(
                current.TenantId,
                ResourceTypeId.Create(binding.Consumer.ResourceType),
                binding.Consumer.ResourceId),
            session,
            ct);
        await appendAuditRecord(
            SecretAudit.BindingRecord(detached, binding, SecretAudit.Detached, request.Actor, consumer?.Resource),
            session,
            ct);
        return detached;
    }
}
