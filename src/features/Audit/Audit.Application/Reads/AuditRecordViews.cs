// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Features.Audit.Application.Reads;

/// <summary>A page of audit records, newest first. There are no totals.</summary>
public sealed record AuditRecordPage(
    AuditRecordDto[] Items,
    string? NextCursor
);

/// <summary>A change vPole accepted. It does not say whether the change has been applied.</summary>
public sealed record AuditRecordDto(
    string Id,
    string ActionId,
    DateTime OccurredAtUtc,
    AuditActorDto Actor,
    AuditSubjectDto[] Subjects,
    AuditChangeDto[] Changes,
    AuditRecordVisibility Visibility
);

/// <summary>A page of platform audit records, newest first. There are no totals.</summary>
public sealed record PlatformAuditRecordPage(
    PlatformAuditRecordDto[] Items,
    string? NextCursor
);

/// <summary>A platform operation vPole accepted. It does not say whether the change has been applied.</summary>
public sealed record PlatformAuditRecordDto(
    string Id,
    string ActionId,
    DateTime OccurredAtUtc,
    AuditActorDto Actor,
    AuditSubjectDto[] Subjects,
    AuditChangeDto[] Changes
);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(UserAuditActorDto), "User")]
[JsonDerivedType(typeof(CredentialAuditActorDto), "Credential")]
[JsonDerivedType(typeof(AutomationAuditActorDto), "Automation")]
[JsonDerivedType(typeof(SystemAuditActorDto), "System")]
public closed record AuditActorDto;

/// <summary>The email is the one known when the change was accepted.</summary>
public sealed record UserAuditActorDto(
    string UserId,
    string? Email
) : AuditActorDto;

public sealed record CredentialAuditActorDto(
    string CredentialType,
    string CredentialId,
    string Name
) : AuditActorDto;

public sealed record AutomationAuditActorDto(
    string SourceType,
    string SourceId,
    string? RunId,
    UserAuditActorDto? RequestedBy
) : AuditActorDto;

public sealed record SystemAuditActorDto(
    string Component
) : AuditActorDto;

/// <summary>A resource the record describes, with its name and group when the change was accepted.</summary>
public sealed record AuditSubjectDto(
    string Type,
    string Id,
    string Name,
    string? ResourceGroupId
);

/// <summary>A changed field. <see cref="Values" /> is absent when no value was recorded.</summary>
public sealed record AuditChangeDto(
    string Field,
    AuditChangeValuesDto? Values
);

/// <summary>A missing value means the field was added or removed.</summary>
public sealed record AuditChangeValuesDto(
    string? Before,
    string? After
);

internal static class AuditRecordViews
{
    public static AuditRecordPage Page(AuditRecordPageResult result) =>
        new(result.Items.Select(From).ToArray(), result.NextCursor);

    public static PlatformAuditRecordPage Page(PlatformAuditRecordPageResult result) =>
        new(result.Items.Select(From).ToArray(), result.NextCursor);

    private static AuditRecordDto From(TenantAuditRecord record) => new(
        record.Id,
        record.ActionId,
        record.OccurredAtUtc,
        Actor(record.Actor),
        Subjects(record.Subjects),
        Changes(record.Changes),
        record.Visibility);

    private static PlatformAuditRecordDto From(PlatformAuditRecord record) => new(
        record.Id,
        record.ActionId,
        record.OccurredAtUtc,
        Actor(record.Actor),
        Subjects(record.Subjects),
        Changes(record.Changes));

    private static AuditSubjectDto[] Subjects(IEnumerable<AuditSubjectRecord> subjects) => subjects
        .Select(subject => new AuditSubjectDto(subject.Type, subject.Id, subject.Name, subject.ResourceGroupId))
        .ToArray();

    private static AuditChangeDto[] Changes(IEnumerable<AuditChangeRecord> changes) => changes
        .Select(change => new AuditChangeDto(
            change.Field,
            change.Values is null ? null : new AuditChangeValuesDto(change.Values.Before, change.Values.After)))
        .ToArray();

    private static AuditActorDto Actor(AuditActorRecord actor) => actor switch
    {
        UserAuditActorRecord user => User(user),
        CredentialAuditActorRecord credential => new CredentialAuditActorDto(
            credential.CredentialType,
            credential.CredentialId,
            credential.Name),
        AutomationAuditActorRecord automation => new AutomationAuditActorDto(
            automation.SourceType,
            automation.SourceId,
            automation.RunId,
            automation.RequestedBy is null ? null : User(automation.RequestedBy)),
        SystemAuditActorRecord system => new SystemAuditActorDto(system.Component),
    };

    private static UserAuditActorDto User(UserAuditActorRecord user) => new(user.UserId, user.Email);
}
