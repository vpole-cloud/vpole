// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Domain;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresUpdateValidationTests
{
    [Fact]
    public void UpdateRejectsUndefinedReplicationMode()
    {
        var request = Request(null, (PostgresReplicationMode)42);

        Assert.False(new UpdatePostgresClusterRequestValidator().Validate(request).IsValid);
    }

    [Fact]
    public void UpdateRejectsSuppliedSingleInstanceSynchronousHa()
    {
        var request = Request(1, PostgresReplicationMode.SynchronousHa);

        Assert.False(new UpdatePostgresClusterRequestValidator().Validate(request).IsValid);
    }

    [Theory]
    [InlineData(3, PostgresReplicationMode.SynchronousHa)]
    [InlineData(1, PostgresReplicationMode.Asynchronous)]
    [InlineData(null, PostgresReplicationMode.SynchronousHa)]
    [InlineData(1, null)]
    public void UpdateLeavesOmittedValuesToTheWorkflow(int? instances, PostgresReplicationMode? mode)
    {
        var request = Request(instances, mode);

        Assert.True(new UpdatePostgresClusterRequestValidator().Validate(request).IsValid);
    }

    private static UpdatePostgresClusterRequest Request(int? instances, PostgresReplicationMode? mode) => new(
        ObjectId.GenerateNewId().ToString(),
        new UpdatePostgresClusterRequestBody(
            1,
            instances is { } count ? FSharpOption<int>.Some(count) : FSharpOption<int>.None,
            FSharpOption<int>.None,
            FSharpOption<string>.None,
            mode is { } value
                ? FSharpOption<PostgresReplicationMode>.Some(value)
                : FSharpOption<PostgresReplicationMode>.None),
        ObjectId.GenerateNewId().ToString(),
        TestData.User);
}
