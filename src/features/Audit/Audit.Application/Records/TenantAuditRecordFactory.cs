// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed record TenantAuditRecordStamp(
    string Id,
    DateTime OccurredAtUtc,
    DateTime ExpiresAtUtc,
    string TraceId,
    string CorrelationId
);

/// <summary>
///     Turns an append request into a stored record. Malformed identifiers and disallowed values are caller
///     bugs and throw before anything is written. Long display text is shortened and long allowed values are
///     reduced to the field name, so a valid change is never blocked by its record.
/// </summary>
internal static class TenantAuditRecordFactory
{
    public static TenantAuditRecord Create(
        AppendTenantAuditRecordRequest request,
        RegisteredTenantAuditAction action,
        TenantAuditRecordStamp stamp)
    {
        if (!AuditIdentifiers.IsIdentifier(request.TenantId))
            throw Invalid(action, "requires a tenant ID.");

        return new TenantAuditRecord(
            stamp.Id,
            request.TenantId,
            action.Id,
            stamp.OccurredAtUtc,
            stamp.ExpiresAtUtc,
            stamp.TraceId,
            stamp.CorrelationId,
            Subjects(request.Subjects, action),
            Actor(request.Actor, action),
            action.Visibility,
            Changes(request.Changes, action));
    }

    private static ImmutableList<AuditSubjectRecord> Subjects(
        IReadOnlyList<AuditSubject> subjects,
        RegisteredTenantAuditAction action)
    {
        if (subjects.Count is 0 or > AuditIdentifiers.MaximumSubjects)
            throw Invalid(action, $"requires 1 to {AuditIdentifiers.MaximumSubjects} subjects.");

        foreach (var subject in subjects)
        {
            if (!AuditIdentifiers.IsNamespacedType(subject.Type) || !AuditIdentifiers.IsIdentifier(subject.Id))
                throw Invalid(action, "has a subject without a namespaced type and an ID.");

            if (subject.ResourceGroupId is not null && !AuditIdentifiers.IsIdentifier(subject.ResourceGroupId))
                throw Invalid(action, "has a subject with an invalid resource-group ID.");
        }

        if (subjects.DistinctBy(subject => (subject.Type, subject.Id)).Count() != subjects.Count)
            throw Invalid(action, "has the same subject more than once.");

        return subjects
            .Select(subject => new AuditSubjectRecord(
                subject.Type,
                subject.Id,
                AuditIdentifiers.LimitText(subject.Name ?? ""),
                subject.ResourceGroupId))
            .ToImmutableList();
    }

    private static AuditActorRecord Actor(AuditActor actor, RegisteredTenantAuditAction action) => actor switch
    {
        AuditUserActor user => User(user, action),
        AuditCredentialActor credential when AuditIdentifiers.IsNamespacedType(credential.CredentialType) &&
            AuditIdentifiers.IsIdentifier(credential.CredentialId) => new CredentialAuditActorRecord(
                credential.CredentialType,
                credential.CredentialId,
                AuditIdentifiers.LimitText(credential.Name ?? "")),
        AuditAutomationActor automation when AuditIdentifiers.IsNamespacedType(automation.SourceType) &&
            AuditIdentifiers.IsIdentifier(automation.SourceId) &&
            (automation.RunId is null || AuditIdentifiers.IsIdentifier(automation.RunId)) =>
            new AutomationAuditActorRecord(
                automation.SourceType,
                automation.SourceId,
                automation.RunId,
                automation.RequestedBy is null ? null : User(automation.RequestedBy, action)),
        AuditSystemActor system when AuditIdentifiers.IsNamespacedType(system.Component) =>
            new SystemAuditActorRecord(system.Component),
        AuditCredentialActor or AuditAutomationActor or AuditSystemActor =>
            throw Invalid(action, "has an actor with a malformed type or ID."),
        null => throw Invalid(action, "requires an actor."),
    };

    private static UserAuditActorRecord User(AuditUserActor user, RegisteredTenantAuditAction action)
    {
        if (!AuditIdentifiers.IsIdentifier(user.UserId))
            throw Invalid(action, "has a user actor without a user ID.");

        var email = string.IsNullOrWhiteSpace(user.Email) ? null : AuditIdentifiers.LimitText(user.Email);
        return new UserAuditActorRecord(user.UserId, email);
    }

    private static ImmutableList<AuditChangeRecord> Changes(
        IReadOnlyList<AuditChange> changes,
        RegisteredTenantAuditAction action)
    {
        if (changes.Count > AuditIdentifiers.MaximumChanges)
            throw Invalid(action, $"has more than {AuditIdentifiers.MaximumChanges} changes.");

        if (changes.Any(change => !AuditIdentifiers.IsFieldName(change.Field)))
            throw Invalid(action, "has a change whose field is not a camelCase path.");

        if (changes.DistinctBy(change => change.Field).Count() != changes.Count)
            throw Invalid(action, "has the same changed field more than once.");

        var disallowed = changes.FirstOrDefault(change =>
            change.Values is not null && !action.ValueFields.Contains(change.Field));
        if (disallowed is not null)
            throw Invalid(action, $"does not allow values for field '{disallowed.Field}'.");

        return changes
            .Select(change => new AuditChangeRecord(change.Field, Values(change.Values)))
            .ToImmutableList();
    }

    private static AuditChangeValuesRecord? Values(AuditChangeValues? values) =>
        values is null || Exceeds(values.Before) || Exceeds(values.After)
            ? null
            : new AuditChangeValuesRecord(values.Before, values.After);

    private static bool Exceeds(string? value) => value?.Length > AuditIdentifiers.MaximumValueLength;

    private static InvalidOperationException Invalid(RegisteredTenantAuditAction action, string problem) =>
        new($"Audit record for action '{action.Id}' {problem}");
}
