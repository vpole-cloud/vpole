// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Users.Application.Auditing;
using Pole.Features.Users.Application.Mongo;
using Pole.Features.Users.Domain;
using Pole.Features.Users.Events;

namespace Pole.Features.Users.Application.AccountSetup;

public sealed record AccountSetupRequested;

public sealed record AccountSetupUserNotFound(
    string UserId
);

public union RequestAccountSetupOutcome(AccountSetupRequested, AccountSetupUserNotFound);

/// <summary>Asks for a new setup email. The identity provider is called later, by the outbox consumer.</summary>
public delegate Task<RequestAccountSetupOutcome> RequestAccountSetup(
    string userId,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoRequestAccountSetup(
    IMongoCollection<PoleUser> users,
    MongoRunTransaction transaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<RequestAccountSetupOutcome> InvokeAsync(
        string userId,
        AuditActor actor,
        CancellationToken cancellationToken = default) => transaction.InvokeOutcomeAsync<RequestAccountSetupOutcome>(
        async (context, ct) =>
        {
            var user = await users.Find(context.Session, UserFilters.ById(userId)).SingleOrDefaultAsync(ct);
            if (user is null)
                return context.Abort(new AccountSetupUserNotFound(userId));

            await storeOutboxWrites(
                context.Session,
                [OutboxWrite.Create(new AccountSetupRequestedEvent(user.Id, EventCore.Create()))],
                ct);
            await appendAuditRecord(UserAudit.AccountSetupRequestedRecord(user, actor), context.Session, ct);
            return context.Commit(new AccountSetupRequested());
        },
        cancellationToken);
}
