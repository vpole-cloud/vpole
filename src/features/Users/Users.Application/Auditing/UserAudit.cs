// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.Users.Domain;

namespace Pole.Features.Users.Application.Auditing;

/// <summary>
///     Platform audit actions of users. A user is named by email; first and last names are recorded by field
///     name only, and nothing from the identity provider is recorded.
/// </summary>
internal static class UserAudit
{
    public const string Namespace = "pole/user";
    public const string Created = Namespace + ".created";
    public const string AccountSetupRequested = Namespace + ".account-setup-requested";

    public static PlatformAuditActions Actions { get; } = new(
        Namespace,
        [new PlatformAuditAction(Created, ["email"]), new PlatformAuditAction(AccountSetupRequested, [])]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest CreatedRecord(PoleUser user, AuditActor actor)
    {
        var changes = new List<AuditChange> { AuditChange.WithValues("email", null, user.Email) };
        if (!string.IsNullOrEmpty(user.FirstName))
            changes.Add(AuditChange.Named("firstName"));
        if (!string.IsNullOrEmpty(user.LastName))
            changes.Add(AuditChange.Named("lastName"));
        return new(Created, actor, [Subject(user)], changes);
    }

    public static AppendPlatformAuditRecordRequest AccountSetupRequestedRecord(PoleUser user, AuditActor actor) =>
        new(AccountSetupRequested, actor, [Subject(user)], []);

    private static AuditSubject Subject(PoleUser user) => new(Namespace, user.Id, user.Email, null);
}
