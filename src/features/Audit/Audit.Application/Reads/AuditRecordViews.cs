// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Audit.Application.Reads;

/// <summary>
///     A page of audit records, newest first. There are no totals. <see cref="RetentionDays" /> is how long the
///     installation keeps a record that it writes now; an older record keeps the time that was set when it was written.
/// </summary>
public sealed record AuditRecordPage(
    AuditRecordDto[] Items,
    string? NextCursor,
    int RetentionDays
);

/// <summary>
///     A change vPole accepted. It does not say whether the change has been applied. <see cref="RequestContext" />
///     is shown only to tenant Admins and Owners.
/// </summary>
public sealed record AuditRecordDto(
    string Id,
    string ActionId,
    DateTime OccurredAtUtc,
    AuditActorDto Actor,
    AuditSubjectDto[] Subjects,
    AuditChangeDto[] Changes,
    AuditRecordVisibility Visibility,
    AuditRequestContextDto? RequestContext
);

/// <summary>
///     A page of platform audit records, newest first. There are no totals. <see cref="RetentionDays" /> has the
///     meaning it has in <see cref="AuditRecordPage" />.
/// </summary>
public sealed record PlatformAuditRecordPage(
    PlatformAuditRecordDto[] Items,
    string? NextCursor,
    int RetentionDays
);

/// <summary>
///     The people of the platform audit records, the one with the latest record first.
///     <see cref="IsTruncated" /> says that there are more people than the read returns.
/// </summary>
public sealed record PlatformAuditPeople(
    PlatformAuditPersonDto[] Items,
    bool IsTruncated
);

/// <summary>A user and the latest email recorded for them, or none when no record has one.</summary>
public sealed record PlatformAuditPersonDto(
    string UserId,
    string? Email
);

/// <summary>A platform operation vPole accepted. It does not say whether the change has been applied.</summary>
public sealed record PlatformAuditRecordDto(
    string Id,
    string ActionId,
    DateTime OccurredAtUtc,
    AuditActorDto Actor,
    AuditSubjectDto[] Subjects,
    AuditChangeDto[] Changes,
    AuditRequestContextDto? RequestContext
);

/// <summary>
///     Where the request came from, for changes made by a user or a credential through the API. Absent for other
///     actors, for records written while recording was off, and for readers who may not see it.
/// </summary>
public sealed record AuditRequestContextDto(
    string? ClientAddress,
    string? UserAgent,
    string? SessionId,
    AuditNetworkDto? Network
);

/// <summary>What the operator's IP databases said about the client address; credit each source as it asks.</summary>
public sealed record AuditNetworkDto(
    AuditNetworkAttributeDto[] Attributes,
    AuditNetworkSourceDto[] Sources
);

/// <summary>
///     One of continentCode, countryCode, country, region, city, asn, asName or asDomain, and the index of its
///     entry in <see cref="AuditNetworkDto.Sources" />.
/// </summary>
public sealed record AuditNetworkAttributeDto(
    string Name,
    string Value,
    int Source
);

/// <summary>The provider and database that supplied attributes, and the credit its licence asks for.</summary>
public sealed record AuditNetworkSourceDto(
    string Provider,
    string Database,
    DateTime BuiltAtUtc,
    string? Attribution,
    string? AttributionUrl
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

/// <summary>
///     A resource the record describes, with its name and group when the change was accepted. A subject in a group the
///     reader may not see is <see cref="Hidden" />: it keeps its type but has no ID, name or group.
/// </summary>
public sealed record AuditSubjectDto(
    string Type,
    string? Id,
    string? Name,
    string? ResourceGroupId,
    bool Hidden = false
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
    /// <summary>
    ///     A tenant page; the request context is included only for readers allowed to see it, and subjects outside
    ///     <paramref name="visibleGroups" /> are hidden.
    /// </summary>
    public static AuditRecordPage Page(
        AuditRecordPageResult result,
        bool includeRequestContext,
        ResourceGroupSelection visibleGroups,
        int retentionDays) => new(
        result.Items.Select(record => From(record, includeRequestContext, visibleGroups)).ToArray(),
        result.NextCursor,
        retentionDays);

    public static PlatformAuditRecordPage Page(PlatformAuditRecordPageResult result, int retentionDays) => new(
        result.Items.Select(From).ToArray(),
        result.NextCursor,
        retentionDays);

    private static AuditRecordDto From(
        TenantAuditRecord record,
        bool includeRequestContext,
        ResourceGroupSelection visibleGroups) => new(
        record.Id,
        record.ActionId,
        record.OccurredAtUtc,
        Actor(record.Actor),
        record.Subjects
            .Select(subject => Visible(subject, visibleGroups) ? Subject(subject) : Hidden(subject))
            .ToArray(),
        Changes(record.Changes),
        record.Visibility,
        includeRequestContext ? RequestContext(record.RequestContext) : null);

    private static PlatformAuditRecordDto From(PlatformAuditRecord record) => new(
        record.Id,
        record.ActionId,
        record.OccurredAtUtc,
        Actor(record.Actor),
        record.Subjects.Select(Subject).ToArray(),
        Changes(record.Changes),
        RequestContext(record.RequestContext));

    private static AuditRequestContextDto? RequestContext(AuditRequestContextRecord? context) => context is null
        ? null
        : new AuditRequestContextDto(
            context.ClientAddress,
            context.UserAgent,
            context.SessionId,
            context.Network is null
                ? null
                : new AuditNetworkDto(
                    context.Network
                        .Attributes
                        .Select(attribute => new AuditNetworkAttributeDto(
                            attribute.Name,
                            attribute.Value,
                            attribute.Source))
                        .ToArray(),
                    context.Network
                        .Sources
                        .Select(source => new AuditNetworkSourceDto(
                            source.Provider,
                            source.Database,
                            source.BuiltAtUtc,
                            source.Attribution,
                            source.AttributionUrl))
                        .ToArray()));

    /// <summary>
    ///     A subject without a group belongs to the tenant, which every reader of the record may see. A subject of several
    ///     groups is visible only when every one of them is.
    /// </summary>
    private static bool Visible(AuditSubjectRecord subject, ResourceGroupSelection groups) =>
        subject.ResourceGroupId is not { } group || groups switch
        {
            AllResourceGroups => true,
            SelectedResourceGroups selected => selected.Ids.Contains(group) &&
                (subject.AdditionalResourceGroupIds ?? []).All(selected.Ids.Contains),
        };

    private static AuditSubjectDto Subject(AuditSubjectRecord subject) => new(
        subject.Type,
        subject.Id,
        subject.Name,
        subject.ResourceGroupId);

    private static AuditSubjectDto Hidden(AuditSubjectRecord subject) => new(subject.Type, null, null, null, true);

    private static AuditChangeDto[] Changes(IEnumerable<AuditChangeRecord> changes) => changes.Select(change =>
            new AuditChangeDto(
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
