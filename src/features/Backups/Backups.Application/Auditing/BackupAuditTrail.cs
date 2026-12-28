// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Domain;

namespace Pole.Features.Backups.Application.Auditing;

/// <summary>
///     Describes changes of backups for the audit log, loading the documents that name their subjects in the caller's
///     session. A command records its entry through its actor; the writes that are not commands append their records
///     here. Automatic work never records.
/// </summary>
public sealed class BackupAuditTrail(
    IMongoCollection<BackupDestination> destinations,
    IMongoCollection<BackupArchive> archives,
    IMongoCollection<BackupPolicy> policies,
    AppendTenantAuditRecord append
)
{
    // The REST writes that are not commands yet record their entry with the user they were given.
    internal Task AppendAsync(
        string tenantId,
        ActorAuditEntry entry,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => append(
        new(tenantId, entry.ActionId, actor, entry.Subjects, entry.Changes),
        session,
        ct);

    /// <summary>What changed for the readers of a policy; <see langword="null" /> when nothing did.</summary>
    internal async Task<ActorAuditEntry?> PolicyUpdatedAsync(
        BackupPolicy before,
        BackupPolicy after,
        BackupDestination destination,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var previous = before.DestinationId == destination.Id
            ? destination
            : await DestinationAsync(before.TenantId, before.DestinationId, session, ct);
        var archive = await ArchiveAsync(after.TenantId, after.ArchiveId, session, ct);
        return BackupAudit.PolicyUpdatedEntry(before, after, archive, previous, destination);
    }

    internal async Task<ActorAuditEntry> PolicyDeletionRequestedAsync(
        BackupPolicy policy,
        IClientSessionHandle session,
        CancellationToken ct) => BackupAudit.PolicyDeletionRequestedEntry(
        policy,
        await ArchiveAsync(policy.TenantId, policy.ArchiveId, session, ct),
        await DestinationAsync(policy.TenantId, policy.DestinationId, session, ct));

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
