// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Database;

/// <summary>
///     The only way to open a transaction in production code. The driver's own <c>WithTransactionAsync</c> leaves a
///     cancelled transaction open, and MongoDB keeps its documents locked for up to about 90 seconds.
/// </summary>
public sealed class MongoRunTransaction(
    IMongoClient client,
    TimeProvider? timeProvider = null
)
{
    /// <summary>
    ///     Runs the operation in a transaction, again after a write conflict, and returns its outcome. A cancellation
    ///     before the commit starts aborts the transaction. After that the commit gets 10 more seconds: the caller still
    ///     receives the outcome when MongoDB confirms it in time. Otherwise the call throws, and it is unknown whether
    ///     the writes were stored.
    /// </summary>
    public Task<TOutcome> InvokeOutcomeAsync<TOutcome>(
        Func<MongoTransactionContext<TOutcome>, CancellationToken, Task<MongoTransactionDecision<TOutcome>>> operation,
        CancellationToken cancellationToken = default)
        where TOutcome : notnull => MongoTransactionPersistence.RunOutcomeAsync(
        client,
        operation,
        timeProvider ?? TimeProvider.System,
        cancellationToken);
}

internal static class MongoTransactionPersistence
{
    /// <summary>How long the end of a transaction, an abort or a commit, may take after a cancellation.</summary>
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(10);

    public static async Task<TOutcome> RunOutcomeAsync<TOutcome>(
        IMongoClient client,
        Func<MongoTransactionContext<TOutcome>, CancellationToken, Task<MongoTransactionDecision<TOutcome>>> operation,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
        where TOutcome : notnull
    {
        using var session = await client.StartSessionAsync(cancellationToken: cancellationToken);
        await using var driver = new DriverCancellation(timeProvider, cancellationToken);
        MongoTransactionDecision<TOutcome> decision;
        try
        {
            decision = await session.WithTransactionAsync(
                async (transactionSession, _) =>
                {
                    driver.StartAttempt();
                    var joinable = new JoinableMongoTransaction(transactionSession);
                    try
                    {
                        var context = new MongoTransactionContext<TOutcome>(transactionSession, joinable);
                        var transactionDecision = await operation(context, cancellationToken);
                        if (transactionDecision is MongoTransactionAbort<TOutcome>)
                            await AbortAsync(transactionSession, timeProvider);
                        else if (joinable.MustAbort)
                            throw new InvalidOperationException(
                                "A joined command aborted, so its transaction cannot commit.");
                        else
                            driver.StartCommit();

                        return transactionDecision;
                    }
                    catch (Exception original)
                    {
                        // Abort before the driver marks the session aborted using the cancelled request token.
                        if (transactionSession.IsInTransaction)
                            try
                            {
                                await AbortAsync(transactionSession, timeProvider);
                            }
                            catch (Exception cleanupFailure)
                            {
                                original.Data["Pole.MongoTransaction.AbortFailure"] = cleanupFailure;
                            }

                        throw;
                    }
                    finally
                    {
                        joinable.Close();
                    }
                },
                cancellationToken: driver.Token);
        }
        catch (OperationCanceledException cancelled) when (cancellationToken.IsCancellationRequested &&
                                                           cancelled.CancellationToken != cancellationToken)
        {
            // Callers such as MassTransit recognize their own cancellation by its token.
            throw new OperationCanceledException(
                driver.IsCommitting
                    ? "The commit of a cancelled transaction was not confirmed in time, so it is unknown whether its writes were stored."
                    : cancelled.Message,
                cancelled,
                cancellationToken);
        }

        return decision switch
        {
            MongoTransactionCommit<TOutcome> commit => commit.Outcome,
            MongoTransactionAbort<TOutcome> abort => abort.Outcome,
        };
    }

    private static async Task AbortAsync(IClientSessionHandle session, TimeProvider timeProvider)
    {
        using var cleanup = new CancellationTokenSource(EndLimit, timeProvider);
        await session.AbortTransactionAsync(cleanup.Token);
    }

    /// <summary>
    ///     The token for the driver: the commands of a transaction, the waits between attempts and the commit. It
    ///     follows the caller at once until a commit starts. The driver treats a commit with a cancelled token as done
    ///     without sending it, so a cancellation from then on only limits its time.
    /// </summary>
    private sealed class DriverCancellation : IAsyncDisposable
    {
        private readonly CancellationToken caller;
        private readonly Lock gate = new();
        private readonly CancellationTokenRegistration registration;
        private readonly CancellationTokenSource source;
        private bool committing;

        public DriverCancellation(TimeProvider timeProvider, CancellationToken caller)
        {
            this.caller = caller;
            source = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
            registration = caller.Register(CallerCancelled);
        }

        public CancellationToken Token => source.Token;

        public bool IsCommitting
        {
            get
            {
                lock (gate)
                {
                    return committing;
                }
            }
        }

        public void StartAttempt() => Enter(commit: false);

        public void StartCommit() => Enter(commit: true);

        public async ValueTask DisposeAsync()
        {
            await registration.DisposeAsync();
            source.Dispose();
        }

        private void Enter(bool commit)
        {
            lock (gate)
            {
                committing = commit;
            }

            // After the change, so a cancellation is either seen here or sees the commit.
            caller.ThrowIfCancellationRequested();
        }

        private void CallerCancelled()
        {
            if (IsCommitting)
                source.CancelAfter(EndLimit);
            else
                source.Cancel();
        }
    }
}
