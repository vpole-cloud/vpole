// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Domain;

namespace Pole.Features.Backups.Application.Auditing;

/// <summary>
///     Appends backup audit records in the caller's transaction, loading the documents that name their
///     subjects in the same session. Only API and GitOps callers use it; automatic work never records.
/// </summary>
public sealed class BackupAuditTrail(
    IMongoCollection<BackupDestination> destinations,
    IMongoCollection<BackupArchive> archives,
    IMongoCollection<BackupPolicy> policies,
    AppendTenantAuditRecord append
)
{
    public Task DestinationCreatedAsync(
        BackupDestination destination,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => append(BackupAudit.DestinationCreatedRecord(destination, actor), session, ct);

    public Task DestinationDeletedAsync(
        BackupDestination destination,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => append(BackupAudit.DestinationDeletedRecord(destination, actor), session, ct);

    public Task PolicyCreatedAsync(
        BackupPolicy policy,
        BackupArchive archive,
        BackupDestination destination,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => append(
        BackupAudit.PolicyCreatedRecord(policy, archive, destination, actor),
        session,
        ct);

    public async Task PolicyUpdatedAsync(
        BackupPolicy before,
        BackupPolicy after,
        BackupDestination destination,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var previous = before.DestinationId == destination.Id
            ? destination
            : await DestinationAsync(before.TenantId, before.DestinationId, session, ct);
        var archive = await ArchiveAsync(after.TenantId, after.ArchiveId, session, ct);
        if (BackupAudit.PolicyUpdatedRecord(before, after, archive, previous, destination, actor) is { } record)
            await append(record, session, ct);
    }

    public async Task PolicyDeletionRequestedAsync(
        BackupPolicy policy,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var archive = await ArchiveAsync(policy.TenantId, policy.ArchiveId, session, ct);
        var destination = await DestinationAsync(policy.TenantId, policy.DestinationId, session, ct);
        await append(BackupAudit.PolicyDeletionRequestedRecord(policy, archive, destination, actor), session, ct);
    }

    public Task BackupRequestedAsync(
        BackupPolicy policy,
        BackupArchive archive,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => append(BackupAudit.BackupRequestedRecord(policy, archive, actor), session, ct);

    public async Task RestoreRequestedAsync(
        BackupArchive archive,
        BackupRestoreSelection selection,
        BackupRestoreResource target,
        BackupRestoreProfiles profiles,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var policy = await policies.Find(session, BackupsFilters<BackupPolicy>.ById(archive.TenantId, archive.PolicyId))
            .SingleOrDefaultAsync(ct);
        await append(
            BackupAudit.RestoreRequestedRecord(archive, selection, target, profiles, policy, actor),
            session,
            ct);
    }

    public async Task ArchiveForgottenAsync(
        BackupArchive archive,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var destination = await DestinationAsync(archive.TenantId, archive.DestinationId, session, ct);
        await append(BackupAudit.ArchiveForgottenRecord(archive, destination, actor), session, ct);
    }

    // A destination cannot be deleted while an archive refers to it, and a policy's archive is retained
    // while the policy exists, so both are present in the caller's transaction.
    private Task<BackupDestination> DestinationAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) =>
        destinations.Find(session, BackupsFilters<BackupDestination>.ById(tenantId, id)).SingleAsync(ct);

    private Task<BackupArchive> ArchiveAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) =>
        archives.Find(session, BackupsFilters<BackupArchive>.ById(tenantId, id)).SingleAsync(ct);
}
