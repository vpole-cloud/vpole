// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Application.Endpoints;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresHttpMappingTests
{
    [Fact]
    public void PostgresOutcomeMapsProviderOwnedComputeError()
    {
        var error = PostgresCommandError.NewCompute(
            new ComputeProfileResolutionError(new ComputeProfileNotFound("compute-1")));

        var problem = PostgresHttpMappings.mapCommandError(error);

        Assert.Equal((int)HttpStatusCode.NotFound, problem.StatusCode);
        Assert.Equal("compute-profiles.not-found", problem.Code);
        Assert.Equal("compute-1", problem.Extensions["computeProfileId"]);
    }

    [Fact]
    public void PostgresOutcomeUsesThePostgresOwnedStateMapping()
    {
        var error = CreatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported;

        var problem = PostgresHttpMappings.mapCreateError(CreatePostgresClusterError.NewCreateState(error));

        Assert.Equal((int)HttpStatusCode.UnprocessableEntity, problem.StatusCode);
        Assert.Equal("postgres.compute.runtime-class-unsupported", problem.Code);
        Assert.Empty(problem.Extensions);
    }

    [Fact]
    public void Every_refused_restore_has_an_answer()
    {
        CreatePostgresClusterStateError[] errors =
        [
            CreatePostgresClusterStateError.PostgresClusterRestoreTargetAlreadyCreated,
            CreatePostgresClusterStateError.PostgresClusterRestoreOperationUnavailable,
            CreatePostgresClusterStateError.PostgresClusterRestorePlacementChanged,
        ];

        Assert.All(
            errors,
            error => Assert.Equal(
                (int)HttpStatusCode.Conflict,
                PostgresHttpMappings.mapCreateError(CreatePostgresClusterError.NewCreateState(error)).StatusCode));
    }
}
