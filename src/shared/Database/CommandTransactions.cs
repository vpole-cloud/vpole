// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Database;

/// <summary>
///     One attempt of an open transaction that commands of other scopes may join. Its owner alone commits or aborts it;
///     once a joined command aborts, the owner can no longer commit.
/// </summary>
public sealed class JoinableMongoTransaction
{
    private readonly IClientSessionHandle session;
    private bool closed;

    internal JoinableMongoTransaction(IClientSessionHandle session) => this.session = session;

    public IClientSessionHandle Session =>
        !closed && session.IsInTransaction
            ? session
            : throw new InvalidOperationException("The transaction to join is no longer open.");

    internal bool MustAbort { get; private set; }

    internal void RequireAbort() => MustAbort = true;

    internal void Close() => closed = true;
}

/// <summary>
///     Runs a command's transaction: its own one, or the one its scope joined. A joined command never commits, so its
///     writes persist only when the owner commits. Create the scope inside the owner's callback, once per attempt.
/// </summary>
public sealed class CommandTransactions(
    MongoRunTransaction transactions
)
{
    private JoinableMongoTransaction? joined;

    /// <summary>Whether the scope takes part in a transaction that another scope owns.</summary>
    public bool IsJoined => joined is not null;

    public void Join(JoinableMongoTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (joined is not null && joined != transaction)
            throw new InvalidOperationException("This scope already joined another transaction.");
        joined = transaction;
    }

    public Task<TOutcome> InvokeOutcomeAsync<TOutcome>(
        Func<MongoTransactionContext<TOutcome>, CancellationToken, Task<MongoTransactionDecision<TOutcome>>> operation,
        CancellationToken cancellationToken = default)
        where TOutcome : notnull => joined is { } owner
        ? InvokeJoinedAsync(owner, operation, cancellationToken)
        : transactions.InvokeOutcomeAsync(operation, cancellationToken);

    private static async Task<TOutcome> InvokeJoinedAsync<TOutcome>(
        JoinableMongoTransaction owner,
        Func<MongoTransactionContext<TOutcome>, CancellationToken, Task<MongoTransactionDecision<TOutcome>>> operation,
        CancellationToken cancellationToken)
        where TOutcome : notnull
    {
        var context = new MongoTransactionContext<TOutcome>(owner.Session, owner);
        MongoTransactionDecision<TOutcome> decision;
        try
        {
            decision = await operation(context, cancellationToken);
        }
        catch
        {
            // The owner might handle the exception, but it must not commit this command's partial writes.
            owner.RequireAbort();
            throw;
        }

        if (decision is MongoTransactionAbort<TOutcome>)
            owner.RequireAbort();

        return decision switch
        {
            MongoTransactionCommit<TOutcome> commit => commit.Outcome,
            MongoTransactionAbort<TOutcome> abort => abort.Outcome,
        };
    }
}
