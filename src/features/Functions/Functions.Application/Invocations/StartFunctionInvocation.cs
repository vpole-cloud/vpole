// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Functions.Application.Auditing;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Invocations;

public sealed record FunctionHasNoActiveRevision(
    string FunctionAppId
);

public sealed record FunctionHandlerNotFound(
    string HandlerName
);

public sealed record FunctionHandlerIsNotTimer(
    string HandlerName
);

public sealed record FunctionTimerNotActive(
    string HandlerName
);

/// <summary>The timer allows one invocation at a time, and one is not finished.</summary>
public sealed record FunctionTimerOverlapForbidden(
    string HandlerName
);

/// <summary>An invocation that a person started is not finished.</summary>
public sealed record FunctionInvocationAlreadyStarted(
    string InvocationId
);

public union StartFunctionInvocationError(
    FunctionAppNotFound,
    FunctionHasNoActiveRevision,
    FunctionHandlerNotFound,
    FunctionHandlerIsNotTimer,
    FunctionTimerNotActive,
    FunctionTimerOverlapForbidden,
    FunctionInvocationAlreadyStarted);

public sealed record StartedFunctionInvocation(
    string InvocationId
);

public union StartFunctionInvocationOutcome(StartedFunctionInvocation, StartFunctionInvocationError);

/// <summary>Starts a timer of the active revision now. The same key always answers with the same invocation.</summary>
public delegate Task<StartFunctionInvocationOutcome> StartFunctionInvocation(
    string tenantId,
    string functionAppId,
    string handlerName,
    string idempotencyKey,
    FunctionInvocationStarter startedBy,
    DateTimeOffset nowUtc,
    CancellationToken cancellationToken = default);

public sealed class MongoStartFunctionInvocation(
    IMongoCollection<FunctionApp> functionApps,
    IMongoCollection<FunctionRevision> functionRevisions,
    IMongoCollection<FunctionInvocation> functionInvocations,
    IMongoCollection<FunctionTimerState> functionTimerStates,
    IMongoCollection<FunctionMeterEvent> functionMeterEvents,
    RunMongoOutcomeTransaction<StartFunctionInvocationOutcome> runTransaction,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<StartFunctionInvocationOutcome> InvokeAsync(
        string tenantId,
        string functionAppId,
        string handlerName,
        string idempotencyKey,
        FunctionInvocationStarter startedBy,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) => runTransaction(
        (transaction, ct) => StartAsync(
            transaction,
            tenantId,
            functionAppId,
            handlerName,
            idempotencyKey,
            startedBy,
            nowUtc,
            ct),
        cancellationToken);

    private async Task<MongoTransactionDecision<StartFunctionInvocationOutcome>> StartAsync(
        MongoTransactionContext<StartFunctionInvocationOutcome> transaction,
        string tenantId,
        string functionAppId,
        string handlerName,
        string idempotencyKey,
        FunctionInvocationStarter startedBy,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var app = await functionApps
            .Find(transaction.Session, FunctionAppFilters.ByTenantAndId(tenantId, functionAppId))
            .FirstOrDefaultAsync(cancellationToken);
        if (app is null)
            return Reject(transaction, new FunctionAppNotFound(functionAppId));

        // Before every other check: a repeat after a lost answer gets its invocation also when that one has finished,
        // another revision is active or the timer is off.
        var invocationId = FunctionInvocation.StartedId(tenantId, functionAppId, handlerName, idempotencyKey);
        var repeated = await functionInvocations.Find(
                transaction.Session,
                FunctionInvocationRetryFilters.ByIdForFunctionApp(app, invocationId))
            .AnyAsync(cancellationToken);
        if (repeated)
            return transaction.Commit(new StartedFunctionInvocation(invocationId));

        if (app.ActiveRevisionId is not { } activeRevisionId)
            return Reject(transaction, new FunctionHasNoActiveRevision(functionAppId));
        var revision = await functionRevisions.Find(
                transaction.Session,
                FunctionRevisionFilters.ByFunctionAppAndIds(tenantId, functionAppId, [activeRevisionId]))
            .SingleAsync(cancellationToken);
        var handler = revision.Spec.Handlers.FirstOrDefault(candidate => string.Equals(
            candidate.Name,
            handlerName,
            StringComparison.Ordinal));
        if (handler is null)
            return Reject(transaction, new FunctionHandlerNotFound(handlerName));
        if (handler.Trigger is not TimerFunctionTriggerSpec trigger)
            return Reject(transaction, new FunctionHandlerIsNotTimer(handlerName));

        var timer = await functionTimerStates.Find(
                transaction.Session,
                FunctionInvocationStartFilters.ActiveTimer(app, activeRevisionId, trigger.TriggerId))
            .FirstOrDefaultAsync(cancellationToken);
        if (timer is null)
            return Reject(transaction, new FunctionTimerNotActive(handlerName));

        // Planned invocations of an app that cannot start add up without a limit, so they are not all read.
        var started = await functionInvocations.Find(
                transaction.Session,
                FunctionInvocationStartFilters.UnfinishedStartOfPerson(timer, invocationId))
            .FirstOrDefaultAsync(cancellationToken);
        if (started is not null)
            return Reject(transaction, new FunctionInvocationAlreadyStarted(started.Id));
        if (timer.ConcurrencyPolicy == TimerConcurrencyPolicy.Forbid && await functionInvocations.Find(
                    transaction.Session,
                    FunctionTimerOccurrenceFilters.ActiveSiblingInvocation(timer, invocationId))
                .AnyAsync(cancellationToken))
            return Reject(transaction, new FunctionTimerOverlapForbidden(handlerName));

        // Also for a timer that allows overlaps. Another start, a planned occurrence, a promotion and a deletion all
        // write the timer, so MongoDB lets only one of them commit and the others look again.
        var stamped = await functionTimerStates.UpdateOneAsync(
            transaction.Session,
            FunctionTimerFilters.ForRetryStamp(timer),
            Builders<FunctionTimerState>.Update.Set(
                candidate => candidate.UpdatedAtUtc,
                nowUtc > timer.UpdatedAtUtc ? nowUtc : timer.UpdatedAtUtc.AddTicks(1)),
            cancellationToken: cancellationToken);
        if (stamped.ModifiedCount != 1)
            throw new InvalidOperationException("Function Timer state changed while an invocation was started.");

        var invocation = FunctionInvocation.Start(timer, idempotencyKey, startedBy, nowUtc);
        await functionInvocations.InsertOneAsync(transaction.Session, invocation, cancellationToken: cancellationToken);
        await functionMeterEvents.InsertOneAsync(
            transaction.Session,
            FunctionMeterEvent.Admitted(invocation, nowUtc),
            cancellationToken: cancellationToken);
        await appendAuditRecord(
            FunctionAudit.InvocationRecord(
                app,
                FunctionAudit.InvocationStarted,
                invocation.Id,
                new AuditUserActor(startedBy.UserId, startedBy.Email)),
            transaction.Session,
            cancellationToken);
        return transaction.Commit(new StartedFunctionInvocation(invocation.Id));
    }

    private static MongoTransactionDecision<StartFunctionInvocationOutcome> Reject(
        MongoTransactionContext<StartFunctionInvocationOutcome> transaction,
        StartFunctionInvocationError error) => transaction.Abort(new StartFunctionInvocationOutcome(error));
}
