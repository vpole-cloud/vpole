// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Core;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Domain;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresUpdateValidationTests
{
    [Theory]
    [InlineData(0, null, null)]
    [InlineData(null, 0, null)]
    [InlineData(null, null, (PostgresReplicationMode)42)]
    public void A_value_that_no_cluster_can_have_is_refused(
        int? instances,
        int? size,
        PostgresReplicationMode? mode) => Assert.False(
        new ConfigurePostgresValidator().Validate(Request(instances, size, mode).ToCommand()).IsValid);

    /// <summary>Only the handler knows the values that a change leaves out.</summary>
    [Fact]
    public void What_the_request_leaves_out_stays_out_of_the_command()
    {
        var command = Request(null, null, PostgresReplicationMode.SynchronousHa).ToCommand();

        Assert.True(new ConfigurePostgresValidator().Validate(command).IsValid);
        Assert.Null(command.Instances);
        Assert.Null(command.StorageSizeGb);
        Assert.Null(command.ComputeProfile);
        Assert.Null(command.ExpectedVersions);
        Assert.Null(command.Accepted);
    }

    [Fact]
    public void The_version_of_the_header_is_the_expected_one()
    {
        var command = Request(1, 5, null, "\"507f1f77bcf86cd799439011.4\"").ToCommand();

        Assert.Equal([new ResourceVersion("507f1f77bcf86cd799439011", 4)], command.ExpectedVersions.Value);
        Assert.Equal(5, command.StorageSizeGb.Value);
    }

    private static UpdatePostgresClusterRequest Request(
        int? instances,
        int? size,
        PostgresReplicationMode? mode,
        string? ifMatch = null) => new(
        "orders",
        new UpdatePostgresClusterRequestBody(
            instances is { } count ? FSharpOption<int>.Some(count) : null,
            mode is { } value ? FSharpOption<PostgresReplicationMode>.Some(value) : null,
            null,
            size is { } gigabytes
                ? FSharpOption<UpdatePostgresClusterStorage>.Some(
                    new UpdatePostgresClusterStorage(FSharpOption<int>.Some(gigabytes)))
                : null),
        TestData.TenantId,
        ifMatch);
}
