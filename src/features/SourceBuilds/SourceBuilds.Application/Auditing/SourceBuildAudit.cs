// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Auditing;

/// <summary>
///     Audit actions of source-build configurations and manual builds. A configuration is recorded in the group it
///     stored from its WebService, so its records follow the WebService's read scope, and is named by its technical
///     name. The Dockerfile is recorded by field name only; build progress, recovery and promotion are not recorded.
/// </summary>
internal static class SourceBuildAudit
{
    public const string Namespace = "pole/source-build-configuration";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Deleted = Namespace + ".deleted";
    public const string BuildStarted = Namespace + ".build-started";

    public const string DockerfileField = "dockerfile";
    public const string BranchField = "branch";
    public const string CommitField = "commit";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Deleted, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BuildStarted, AuditVisibility.ResourceReaders, [BranchField, CommitField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    public static AppendTenantAuditRecordRequest CreatedRecord(
        SourceBuildConfiguration configuration,
        AuditActor actor) => Record(Created, configuration, actor, []);

    public static AppendTenantAuditRecordRequest
        UpdatedRecord(SourceBuildConfiguration configuration, AuditActor actor) => Record(
        Updated,
        configuration,
        actor,
        [AuditChange.Named(DockerfileField)]);

    public static AppendTenantAuditRecordRequest DeletedRecord(
        SourceBuildConfiguration configuration,
        AuditActor actor) => Record(Deleted, configuration, actor, []);

    public static AppendTenantAuditRecordRequest BuildStartedRecord(
        SourceBuildConfiguration configuration,
        SourceBuildJob job,
        AuditActor actor) => Record(
        BuildStarted,
        configuration,
        actor,
        [
            AuditChange.WithValues(BranchField, null, job.Branch),
            AuditChange.WithValues(CommitField, null, job.CommitSha),
        ]);

    private static AppendTenantAuditRecordRequest Record(
        string actionId,
        SourceBuildConfiguration configuration,
        AuditActor actor,
        IReadOnlyList<AuditChange> changes) => new(
        configuration.TenantId,
        actionId,
        actor,
        [new AuditSubject(Namespace, configuration.Id, configuration.TechnicalName, configuration.ResourceGroupId)],
        changes);
}
