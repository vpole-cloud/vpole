// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.Auditing;

/// <summary>
///     Resource group audit actions, including its isolation scopes and runtime cells. Those have no
///     timeline of their own, so their records name the group first and the scope or cell second. The
///     description and tags are recorded by field name only.
/// </summary>
internal static class ResourceGroupAudit
{
    public const string Namespace = "pole/resource-group";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string IsolationScopeCreated = Namespace + ".isolation-scope-created";
    public const string IsolationScopeDeletionRequested = Namespace + ".isolation-scope-deletion-requested";
    public const string RuntimeCellRetried = Namespace + ".runtime-cell-retried";

    public const string DescriptionField = "description";
    public const string TagsField = "tags";

    /// <summary>The retried operation of a runtime cell: reconciliation or deletion.</summary>
    public const string OperationField = "operation";

    public const string IsolationScopeSubjectType = "pole/isolation-scope";

    /// <summary>A runtime cell is named by its Kubernetes namespace.</summary>
    public const string RuntimeCellSubjectType = "pole/runtime-cell";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(DeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(IsolationScopeCreated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(IsolationScopeDeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(RuntimeCellRetried, AuditVisibility.ResourceReaders, [OperationField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    public static AuditSubject Subject(ResourceGroup group) => new(
        Namespace,
        group.Id,
        group.Name,
        group.Id);

    public static AppendTenantAuditRecordRequest Record(
        ResourceGroup group,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange>? changes = null) =>
        new(group.TenantId, actionId, actor, [Subject(group)], changes ?? []);

    public static AppendTenantAuditRecordRequest ScopeRecord(
        ResourceGroup group,
        IsolationScope scope,
        string actionId,
        AuditActor actor) => new(
        group.TenantId,
        actionId,
        actor,
        [Subject(group), new AuditSubject(IsolationScopeSubjectType, scope.Id, scope.Name, scope.ResourceGroupId)],
        []);

    public static AppendTenantAuditRecordRequest RuntimeCellRecord(
        ResourceGroup group,
        RuntimeCell cell,
        string operation,
        AuditActor actor) => new(
        group.TenantId,
        RuntimeCellRetried,
        actor,
        [
            Subject(group),
            new AuditSubject(RuntimeCellSubjectType, cell.Id, cell.KubernetesNamespace, cell.ResourceGroupId),
        ],
        [AuditChange.WithValues(OperationField, null, operation)]);

    /// <summary>The description and tag changes of an accepted update, by field name only.</summary>
    public static IReadOnlyList<AuditChange> UpdateChanges(ResourceGroup before, ResourceGroup after)
    {
        var changes = new List<AuditChange>();
        if (!string.Equals(before.Description, after.Description, StringComparison.Ordinal))
            changes.Add(AuditChange.Named(DescriptionField));
        if (!before.Tags.SetEquals(after.Tags))
            changes.Add(AuditChange.Named(TagsField));
        return changes;
    }
}
