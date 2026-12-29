// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Mediator;
using Xunit;
using Xunit.Sdk;

namespace Pole.Features.Postgres.Tests.Integration;

internal static class PostgresOutcomeAssertions
{
    public static PostgresSaved AssertSaved(this MediatorResult<PostgresCommandOutcome> result) =>
        HandlerOutcome(result) switch
        {
            PostgresCommandOutcome.PostgresCommandSaved saved => saved.Item,
            PostgresCommandOutcome.PostgresCommandRefused refused => throw Unexpected(
                "PostgreSQL command",
                refused.Item),
            _ => throw new XunitException("Unknown PostgreSQL command outcome."),
        };

    public static PostgresCommandError AssertRefused(this MediatorResult<PostgresCommandOutcome> result) =>
        Assert.IsType<PostgresCommandOutcome.PostgresCommandRefused>(HandlerOutcome(result)).Item;

    /// <summary>Why the creation itself failed, after its references were found and its quota was reserved.</summary>
    public static CreatePostgresClusterError
        AssertCreationRefused(this MediatorResult<PostgresCommandOutcome> result) =>
        Assert.IsType<PostgresCommandError.Creation>(result.AssertRefused()).Item;

    public static UpdatePostgresClusterPasswordResponse AssertPasswordUpdated(
        this MediatorResult<UpdatePostgresClusterPasswordOutcome> result) => HandlerOutcome(result) switch
    {
        UpdatePostgresClusterPasswordOutcome.PostgresClusterPasswordUpdated updated => updated.Item,
        UpdatePostgresClusterPasswordOutcome.UpdatePostgresClusterPasswordRejected rejected => throw Unexpected(
            "PostgreSQL password rotation",
            rejected.Item),
        _ => throw new XunitException("Unknown PostgreSQL password rotation outcome."),
    };

    public static GetPostgresClusterConnectionStringResponse AssertConnectionString(
        this MediatorResult<GetPostgresClusterConnectionStringOutcome> result) => HandlerOutcome(result) switch
    {
        GetPostgresClusterConnectionStringOutcome.PostgresClusterConnectionString response => response.Item,
        GetPostgresClusterConnectionStringOutcome.GetPostgresClusterConnectionStringRejected rejected =>
            throw Unexpected("PostgreSQL connection string", rejected.Item),
        _ => throw new XunitException("Unknown PostgreSQL connection string outcome."),
    };

    private static TOutcome HandlerOutcome<TOutcome>(MediatorResult<TOutcome> result)
        where TOutcome : notnull => result.Match(
        outcome => outcome,
        rejected => throw new XunitException(
            $"Expected a PostgreSQL handler outcome, but the pipeline returned " +
            $"'{rejected.Reason.GetType().Name}'."));

    private static XunitException Unexpected(string operation, object error) => new(
        $"Expected {operation} success, but received {error.GetType().Name}: {error}");
}
