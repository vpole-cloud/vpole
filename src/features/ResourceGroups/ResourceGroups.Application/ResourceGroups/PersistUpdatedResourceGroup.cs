// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.Mongo;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;

namespace Pole.Features.ResourceGroups.Application.ResourceGroups;

public union PersistUpdatedResourceGroupOutcome(ResourceGroup, ResourceGroupRevisionConflict);

public delegate Task<PersistUpdatedResourceGroupOutcome> PersistUpdatedResourceGroup(
    ResourceGroup current,
    ResourceGroup replacement,
    ResourceGroupUpdatedEventChanges changes,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistUpdatedResourceGroup(
    IMongoCollection<ResourceGroup> resourceGroups,
    StoreOutboxWrites storeOutboxWrites,
    RunMongoOutcomeTransaction<PersistUpdatedResourceGroupOutcome> runMongoTransaction,
    IGitOpsMutations git,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<PersistUpdatedResourceGroupOutcome> InvokeAsync(
        ResourceGroup current,
        ResourceGroup replacement,
        ResourceGroupUpdatedEventChanges changes,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        ArgumentNullException.ThrowIfNull(changes);
        if (!string.Equals(current.Id, replacement.Id, StringComparison.Ordinal) || !string.Equals(
                current.TenantId,
                replacement.TenantId,
                StringComparison.Ordinal))
            throw new ArgumentException(
                "A resource-group replacement must preserve identity and tenant ownership.",
                nameof(replacement));

        return runMongoTransaction(
            async (transaction, ct) =>
            {
                if (!await git.AuthorizeAsync(
                        new AuthorizeGitResourceMutationRequest(
                            TenantId: current.TenantId,
                            Kind: "ResourceGroup",
                            ResourceId: current.Id),
                        session: transaction.Session,
                        ct: ct))
                    return transaction.Abort(
                        new ResourceGroupRevisionConflict(
                            current.Id,
                            ResourceGroupRevisionConflictReason.GitOwnedConfiguration));
                if (replacement.Revision == current.Revision)
                    return transaction.Commit(current);
                if (replacement.Revision != current.Revision)
                {
                    var write = await resourceGroups.ReplaceOneAsync(
                        transaction.Session,
                        ResourceGroupFilters.AtRevisionAndRegistrationFence(current),
                        replacement,
                        cancellationToken: ct);
                    if (write.ModifiedCount != 1)
                        return transaction.Abort(
                            new ResourceGroupRevisionConflict(
                                current.Id,
                                ResourceGroupRevisionConflictReason.ExpectedRevisionConflict));
                }

                await storeOutboxWrites(
                    transaction.Session,
                    [
                        OutboxWrite.Create(
                            new ResourceGroupUpdatedEvent(
                                replacement.Id,
                                replacement.Name,
                                replacement.Description,
                                changes,
                                replacement.Revision)
                            {
                                EventCore = EventCore.Create(replacement.TenantId),
                            }),
                    ],
                    ct);
                var auditChanges = ResourceGroupAudit.UpdateChanges(current, replacement);
                if (auditChanges.Count > 0)
                    await appendAuditRecord(
                        ResourceGroupAudit.Record(replacement, ResourceGroupAudit.Updated, actor, auditChanges),
                        transaction.Session,
                        ct);
                return transaction.Commit(replacement);
            },
            cancellationToken);
    }
}
