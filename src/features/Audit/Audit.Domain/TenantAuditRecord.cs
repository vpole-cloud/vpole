// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Audit.Domain;

/// <summary>Who may read a record on a resource timeline.</summary>
public enum AuditRecordVisibility
{
    ResourceReaders,
    Administrators,
}

/// <summary>
///     An append-only record of a change that vPole accepted for a tenant. It is written in the
///     transaction of the change it describes and is never updated or deleted by vPole; the TTL
///     index removes it after <see cref="ExpiresAtUtc" />.
/// </summary>
public sealed record TenantAuditRecord(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string ActionId,
    DateTime OccurredAtUtc,
    DateTime ExpiresAtUtc,
    string TraceId,
    string CorrelationId,
    ImmutableList<AuditSubjectRecord> Subjects,
    AuditActorRecord Actor,
    [property: BsonRepresentation(BsonType.String)]
    AuditRecordVisibility Visibility,
    ImmutableList<AuditChangeRecord> Changes,
    [property: BsonIgnoreIfNull]
    AuditRequestContextRecord? RequestContext
) : ITenantOwned;

/// <summary>
///     A resource the record describes, with its name and group at the time of the change. A resource of several groups
///     also stores its other groups in <see cref="AdditionalResourceGroupIds" />, which is absent for every other subject.
/// </summary>
/// <remarks>Without <see cref="BsonNoIdAttribute" /> the driver would store the nested ID as <c>_id</c>.</remarks>
[BsonNoId]
public sealed record AuditSubjectRecord(
    string Type,
    string Id,
    string Name,
    string? ResourceGroupId,
    [property: BsonIgnoreIfNull]
    ImmutableList<string>? AdditionalResourceGroupIds
);

/// <summary>
///     A changed field. <see cref="Values" /> is present only when the action allows the field's values
///     and they fit the stored limits; otherwise only the field name is kept.
/// </summary>
public sealed record AuditChangeRecord(
    string Field,
    AuditChangeValuesRecord? Values
);

/// <summary>Recorded values of a field. A missing value means the field was added or removed.</summary>
public sealed record AuditChangeValuesRecord(
    string? Before,
    string? After
);

[BsonDiscriminator("actor", RootClass = true)]
[BsonKnownTypes(
    typeof(UserAuditActorRecord),
    typeof(CredentialAuditActorRecord),
    typeof(AutomationAuditActorRecord),
    typeof(SystemAuditActorRecord))]
public closed record AuditActorRecord;

/// <summary>A signed-in user, with the email known at the time of the change.</summary>
[BsonDiscriminator("user")]
public sealed record UserAuditActorRecord(
    string UserId,
    string? Email
) : AuditActorRecord;

/// <summary>A non-user credential, such as a deployment token.</summary>
[BsonDiscriminator("credential")]
public sealed record CredentialAuditActorRecord(
    string CredentialType,
    string CredentialId,
    string Name
) : AuditActorRecord;

/// <summary>Automation such as a GitOps source or a source build, optionally requested by a user.</summary>
[BsonDiscriminator("automation")]
public sealed record AutomationAuditActorRecord(
    string SourceType,
    string SourceId,
    string? RunId,
    UserAuditActorRecord? RequestedBy
) : AuditActorRecord;

/// <summary>A vPole component acting without a user or credential.</summary>
[BsonDiscriminator("system")]
public sealed record SystemAuditActorRecord(
    string Component
) : AuditActorRecord;
