// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.GitOps.Domain;

namespace Pole.Features.GitOps.Application.Auditing;

/// <summary>
///     Audit actions of GitOps sources requested through the API. A source belongs to the tenant, not a
///     resource group, and is named by its repository display URL. Runs of a source act as its own
///     automation actor and are recorded by the features they change.
/// </summary>
internal static class GitOpsSourceAudit
{
    public const string Namespace = AuditSourceTypes.GitOps;
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Deleted = Namespace + ".deleted";
    public const string Paused = Namespace + ".paused";
    public const string Resumed = Namespace + ".resumed";
    public const string SyncRequested = Namespace + ".sync-requested";
    public const string RetryRequested = Namespace + ".retry-requested";
    public const string PreviewConfirmed = Namespace + ".preview-confirmed";

    public const string BranchField = "branch";
    public const string ManifestDirectoryField = "manifestDirectory";
    public const string PollIntervalField = "pollIntervalSeconds";
    public const string PruneField = "prune";
    public const string RunField = "run";
    public const string IntentField = "intent";
    public const string RepositoryField = "repository";

    private static readonly string[] SourceFields =
        [BranchField, ManifestDirectoryField, PollIntervalField, PruneField];

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, SourceFields),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, [PollIntervalField, PruneField]),
            new TenantAuditAction(Deleted, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Paused, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Resumed, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(SyncRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(RetryRequested, AuditVisibility.ResourceReaders, [RunField]),
            new TenantAuditAction(
                PreviewConfirmed,
                AuditVisibility.ResourceReaders,
                [IntentField, RunField, RepositoryField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    /// <summary>The repository root as manifest directory is omitted.</summary>
    public static AppendTenantAuditRecordRequest CreatedRecord(RepositorySource source, AuditActor actor)
    {
        var changes = new List<AuditChange> { AuditChange.WithValues(BranchField, null, source.Repository.Branch) };
        if (source.Repository.ManifestDirectory.Length > 0)
            changes.Add(AuditChange.WithValues(ManifestDirectoryField, null, source.Repository.ManifestDirectory));
        changes.Add(AuditChange.WithValues(PollIntervalField, null, PollInterval(source)));
        changes.Add(AuditChange.WithValues(PruneField, null, source.Prune.ToString()));
        return new(source.TenantId, Created, actor, [Subject(source)], changes);
    }

    public static AppendTenantAuditRecordRequest UpdatedRecord(
        RepositorySource before,
        RepositorySource after,
        AuditActor actor)
    {
        var changes = new List<AuditChange>();
        if (before.Sync != after.Sync)
            changes.Add(AuditChange.WithValues(PollIntervalField, PollInterval(before), PollInterval(after)));
        if (before.Prune != after.Prune)
            changes.Add(AuditChange.WithValues(PruneField, before.Prune.ToString(), after.Prune.ToString()));
        return new(after.TenantId, Updated, actor, [Subject(after)], changes);
    }

    public static AppendTenantAuditRecordRequest Record(
        string actionId,
        RepositorySource source,
        AuditActor actor) => new(source.TenantId, actionId, actor, [Subject(source)], []);

    public static AppendTenantAuditRecordRequest RetryRequestedRecord(
        RepositorySource source,
        string retriedRunId,
        AuditActor actor) => new(
        source.TenantId,
        RetryRequested,
        actor,
        [Subject(source)],
        [AuditChange.WithValues(RunField, null, retriedRunId)]);

    /// <summary>A relocation also records the repository it moves the source to.</summary>
    public static AppendTenantAuditRecordRequest PreviewConfirmedRecord(
        RepositorySource before,
        RepositorySource after,
        GitPreviewIntent intent,
        string runId,
        AuditActor actor)
    {
        var changes = new List<AuditChange>
        {
            AuditChange.WithValues(IntentField, null, IntentName(intent)),
            AuditChange.WithValues(RunField, null, runId),
        };
        if (before.DisplayUrl != after.DisplayUrl)
            changes.Add(AuditChange.WithValues(RepositoryField, before.DisplayUrl, after.DisplayUrl));
        return new(after.TenantId, PreviewConfirmed, actor, [Subject(after)], changes);
    }

    private static string IntentName(GitPreviewIntent intent) => intent switch
    {
        GitPreviewResourceChanges => "resource-changes",
        GitPreviewAdoption => "adoption",
        GitPreviewRemoval => "removal",
        GitPreviewReplacement => "replacement",
        GitPreviewDetachSource => "detach",
        GitPreviewRelocateSource => "relocate",
    };

    private static string PollInterval(RepositorySource source) =>
        ((long)source.Sync.PollInterval.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    private static AuditSubject Subject(RepositorySource source) => new(Namespace, source.Id, source.DisplayUrl, null);
}
