// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.Quotas.Contracts.HttpMapping.QuotaContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;
using static Pole.Features.ResourceGroups.Contracts.HttpMapping.ResourceGroupContractHttpMappings;
using ComputeHttpMappings = Pole.Features.ComputeProfiles.Contracts.HttpMapping.ComputeProfileContractHttpMappings;
using StorageHttpMappings = Pole.Features.StorageProfiles.Contracts.HttpMapping.StorageProfileContractHttpMappings;

namespace Pole.Features.RedisServices.Application.Common;

public static class RedisHttpMappings
{
    private static HttpProblem MapNameAlreadyExists(RedisServiceNameAlreadyExists error) => Problem(
        HttpStatusCode.Conflict,
        "redis.name-already-exists",
        "Redis service name already exists in this tenant",
        ("name", error.Name));

    public static HttpProblem MapNotFound(RedisServiceNotFound error) => Problem(
        HttpStatusCode.NotFound,
        RedisGroupLocator.NotFound.Code,
        RedisGroupLocator.NotFound.Title,
        (RedisGroupLocator.NotFound.ResourceIdName, error.RedisId));

    private static HttpProblem MapUpdateUnavailable(RedisUpdateUnavailable unavailable) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.update-unavailable",
        "Redis service cannot be updated in its current lifecycle",
        ("redisId", unavailable.RedisId));

    private static HttpProblem MapStorageProfileChangeNotAllowed(RedisStorageProfileChangeNotAllowed rejected) =>
        Problem(
            HttpStatusCode.UnprocessableEntity,
            "redis-services.storage-profile-change-not-allowed",
            "Storage profile cannot be changed for an existing Redis service",
            ("redisId", rejected.RedisId));

    private static HttpProblem MapDeletionResourceDeploymentMissing(RedisDeletionResourceDeploymentMissing missing) =>
        Problem(
            HttpStatusCode.Conflict,
            "redis-services.deletion-deployment-missing",
            "Deleting Redis service has no resource deployment",
            ("redisId", missing.RedisId));

    private static HttpProblem MapStorageResizeUnsupported(RedisStorageResizeUnsupported rejected) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "redis-services.storage-resize-unsupported",
        "Native Redis storage size is fixed after creation",
        ("redisId", rejected.RedisId));

    private static HttpProblem MapUpdateConflict(RedisUpdateConflict error) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.update.concurrent-change",
        "Redis service changed concurrently",
        ("redisId", error.RedisId));

    private static HttpProblem MapRevisionChanged(RedisRevisionChanged changed) => Problem(
        HttpStatusCode.PreconditionFailed,
        "redis-services.revision-changed",
        "Redis service changed after you read it",
        ("redisId", changed.RedisId));

    private static HttpProblem MapDeletionConflict(RedisDeletionConflict error) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.deletion.concurrent-change",
        "Redis service changed concurrently while deletion was being accepted",
        ("redisId", error.RedisId));

    private static HttpProblem MapRestoreUnavailable(RedisRestoreUnavailable unavailable) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.restore-unavailable",
        "Only a deleted Redis service can be restored, and only until its deletion deadline",
        ("redisId", unavailable.RedisId));

    private static HttpProblem MapEraseUnavailable(RedisEraseUnavailable unavailable) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.erase-unavailable",
        "Only a deleted Redis service can be erased",
        ("redisId", unavailable.RedisId));

    private static HttpProblem MapConnectionsNotConfirmed(RedisConnectionsNotConfirmed error) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.connections-not-confirmed",
        "Read and confirm the connections that this deletion removes",
        ("redisId", error.RedisId));

    private static HttpProblem MapSecretBindingRemovalRequired(RedisSecretBindingRemovalRequired error) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.secret-bindings-removal-required",
        "Remove Git-owned Secret bindings before deleting the Redis service",
        ("redisId", error.RedisId));

    private static HttpProblem MapGitOwned(RedisGitOwnedConfiguration error) => Problem(
        HttpStatusCode.Conflict,
        "redis-services.git-owned-configuration",
        "Redis configuration is managed by GitOps",
        ("redisId", error.RedisId));

    public static HttpProblem MapCommandError(RedisCommandError error) => error switch
    {
        RedisNameNotFound missing => Problem(
            HttpStatusCode.NotFound,
            RedisGroupLocator.NotFound.Code,
            RedisGroupLocator.NotFound.Title,
            ("name", missing.Name)),
        RedisServiceNameAlreadyExists exists => MapNameAlreadyExists(exists),
        RedisReferenceUnavailable unavailable => MapReferenceUnavailable(unavailable),
        DeploymentTargetNewWorkloadAdmissionError target => MapNewWorkloadAdmissionError(target),
        ComputeProfileResolutionError compute => ComputeHttpMappings.MapResolutionError(compute),
        StorageProfileResolutionError storage => StorageHttpMappings.MapResolutionError(storage),
        ResourceRegistrationMutationError registration => MapRegistrationMutationError(registration),
        CreateResourceDeploymentError placement => MapDeploymentError(placement),
        ResourceDeploymentMutationError placement => MapMutationError(placement),
        RedisRevisionChanged changed => MapRevisionChanged(changed),
        RedisUpdateConflict conflict => MapUpdateConflict(conflict),
        RedisUpdateUnavailable unavailable => MapUpdateUnavailable(unavailable),
        RedisRestoreUnavailable unavailable => MapRestoreUnavailable(unavailable),
        RedisEraseUnavailable unavailable => MapEraseUnavailable(unavailable),
        RedisStorageProfileChangeNotAllowed rejected => MapStorageProfileChangeNotAllowed(rejected),
        RedisStorageResizeUnsupported rejected => MapStorageResizeUnsupported(rejected),
        RedisGitOwnedConfiguration owned => MapGitOwned(owned),
        RedisConnectionsNotConfirmed unconfirmed => MapConnectionsNotConfirmed(unconfirmed),
        RedisSecretBindingRemovalRequired bindings => MapSecretBindingRemovalRequired(bindings),
        RedisDeletionConflict conflict => MapDeletionConflict(conflict),
        RedisDeletionResourceDeploymentMissing missing => MapDeletionResourceDeploymentMissing(missing),
        QuotaExecutionError quota => MapExecutionError(quota),
        ActorDeclined declined => MapActorDeclined(declined),
    };

    private static HttpProblem MapReferenceUnavailable(RedisReferenceUnavailable unavailable) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "redis-services.reference-unavailable",
        "The Redis service refers to something that does not exist or that it cannot use",
        ("field", unavailable.Reference switch
        {
            RedisReference.IsolationScope => "placement.isolationScope",
            RedisReference.ComputeProfile => "placement.computeProfile",
            RedisReference.StorageProfile => "storage.profile",
            _ => throw new ArgumentOutOfRangeException(nameof(unavailable)),
        }),
        ("name", unavailable.Name));

    private static HttpProblem Problem(
        HttpStatusCode status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        (int)status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));
}
