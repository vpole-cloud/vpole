// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Auditing;

/// <summary>
///     Audit actions of Git provider connections and linked source repositories. Both belong to the tenant,
///     not a resource group, and are named by their technical name. Setup state, provider tokens and
///     webhook payloads are never recorded.
/// </summary>
internal static class GitProviderAudit
{
    public const string ConnectionNamespace = "pole/git-provider-connection";
    public const string ConnectionConnected = ConnectionNamespace + ".connected";
    public const string ConnectionDeleted = ConnectionNamespace + ".deleted";

    public const string RepositoryNamespace = "pole/source-repository";
    public const string RepositoryLinked = RepositoryNamespace + ".linked";
    public const string RepositoryRemoved = RepositoryNamespace + ".removed";

    public const string AccountField = "account";
    public const string AccountTypeField = "accountType";
    public const string RepositorySelectionField = "repositorySelection";
    public const string RepositoryField = "repository";
    public const string BranchField = "branch";

    public static TenantAuditActions ConnectionActions { get; } = new(
        ConnectionNamespace,
        [
            new TenantAuditAction(
                ConnectionConnected,
                AuditVisibility.ResourceReaders,
                [AccountField, AccountTypeField, RepositorySelectionField]),
            new TenantAuditAction(ConnectionDeleted, AuditVisibility.ResourceReaders, [AccountField]),
        ]);

    public static TenantAuditActions RepositoryActions { get; } = new(
        RepositoryNamespace,
        [
            new TenantAuditAction(RepositoryLinked, AuditVisibility.ResourceReaders, [RepositoryField, BranchField]),
            new TenantAuditAction(RepositoryRemoved, AuditVisibility.ResourceReaders, [RepositoryField, BranchField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    /// <summary>The user who started the setup; setup attempts keep no email.</summary>
    public static AuditActor SetupUser(GitHubSetupAttempt attempt) => new AuditUserActor(attempt.InitiatedByUserId, null);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    /// <summary>A new connection, or a completed setup of a linked installation; only changed fields are stored.</summary>
    public static AppendTenantAuditRecordRequest ConnectedRecord(
        GitProviderConnection? before,
        GitProviderConnection after,
        AuditActor actor)
    {
        var changes = new List<AuditChange>();
        Add(changes, AccountField, before?.AccountLogin, after.AccountLogin);
        Add(changes, AccountTypeField, before?.AccountType.ToString(), after.AccountType.ToString());
        Add(
            changes,
            RepositorySelectionField,
            before?.RepositorySelection.ToString(),
            after.RepositorySelection.ToString());
        return new(after.TenantId, ConnectionConnected, actor, [Subject(after)], changes);
    }

    public static AppendTenantAuditRecordRequest ConnectionDeletedRecord(
        GitProviderConnection connection,
        AuditActor actor) => new(
        connection.TenantId,
        ConnectionDeleted,
        actor,
        [Subject(connection)],
        [AuditChange.WithValues(AccountField, connection.AccountLogin, null)]);

    public static AppendTenantAuditRecordRequest RepositoryLinkedRecord(
        SourceRepository repository,
        AuditActor actor) => new(
        repository.TenantId,
        RepositoryLinked,
        actor,
        [Subject(repository)],
        [
            AuditChange.WithValues(RepositoryField, null, repository.RepositoryFullName),
            AuditChange.WithValues(BranchField, null, repository.Branch),
        ]);

    public static AppendTenantAuditRecordRequest RepositoryRemovedRecord(
        SourceRepository repository,
        AuditActor actor) => new(
        repository.TenantId,
        RepositoryRemoved,
        actor,
        [Subject(repository)],
        [
            AuditChange.WithValues(RepositoryField, repository.RepositoryFullName, null),
            AuditChange.WithValues(BranchField, repository.Branch, null),
        ]);

    private static void Add(List<AuditChange> changes, string field, string? before, string after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
            changes.Add(AuditChange.WithValues(field, before, after));
    }

    private static AuditSubject Subject(GitProviderConnection connection) =>
        new(ConnectionNamespace, connection.Id, connection.TechnicalName, null);

    private static AuditSubject Subject(SourceRepository repository) =>
        new(RepositoryNamespace, repository.Id, repository.TechnicalName, null);
}
