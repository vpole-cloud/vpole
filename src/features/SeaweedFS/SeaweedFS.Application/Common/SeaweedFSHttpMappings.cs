// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.Quotas.Contracts.HttpMapping.QuotaContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;
using static Pole.Features.ResourceGroups.Contracts.HttpMapping.ResourceGroupContractHttpMappings;
using ComputeHttpMappings = Pole.Features.ComputeProfiles.Contracts.HttpMapping.ComputeProfileContractHttpMappings;
using StorageHttpMappings = Pole.Features.StorageProfiles.Contracts.HttpMapping.StorageProfileContractHttpMappings;

namespace Pole.Features.SeaweedFS.Application.Common;

public static class SeaweedFSHttpMappings
{
    public static HttpProblem MapNameAlreadyExists(SeaweedFSServiceNameAlreadyExists _) => Problem(
        409,
        "name-conflict",
        "SeaweedFS name already exists in this tenant");

    public static HttpProblem MapCommandError(SeaweedFSCommandError error) => error switch
    {
        SeaweedFSNameNotFound missing => Problem(
            404,
            "not-found",
            "SeaweedFS resource not found",
            ("name", missing.Name)),
        SeaweedFSServiceNameAlreadyExists exists => MapNameAlreadyExists(exists),
        SeaweedFSReferenceUnavailable unavailable => Problem(
            422,
            "reference-unavailable",
            "The SeaweedFS instance refers to something that does not exist or that it cannot use",
            ("field", FieldOf(unavailable.Reference)),
            ("name", unavailable.Name)),
        SeaweedFSRuntimeClassUnsupported => Problem(
            422,
            "runtime-class-unsupported",
            "Select a compute profile without a runtime class for SeaweedFS"),
        DeploymentTargetNewWorkloadAdmissionError target => MapNewWorkloadAdmissionError(target),
        ComputeProfileResolutionError compute => ComputeHttpMappings.MapResolutionError(compute),
        StorageProfileResolutionError storage => StorageHttpMappings.MapResolutionError(storage),
        ResourceRegistrationMutationError registration => MapRegistrationMutationError(registration),
        CreateResourceDeploymentError placement => MapDeploymentError(placement),
        ResourceDeploymentMutationError placement => MapMutationError(placement),
        PostgresManagedDatabaseUnavailable => Problem(
            422,
            "metadata-postgres-unavailable",
            "Metadata Postgres is unavailable for this tenant"),
        PostgresManagedDatabaseIneligible => Problem(
            422,
            "metadata-postgres-ineligible",
            "Metadata Postgres must be synchronous HA"),
        PostgresManagedDatabaseChanged => Problem(
            409,
            "metadata-postgres-changed",
            "Metadata Postgres changed concurrently"),
        PostgresManagedDatabaseProtectionUnavailable => Problem(
            503,
            "metadata-protection-unavailable",
            "Metadata credential protection unavailable"),
        ManagedSecretEncryptionUnavailable => Problem(
            503,
            "encryption-unavailable",
            "Credential encryption unavailable"),
        ManagedSecretReferenceRejected => Problem(409, "secret-reference-rejected", "Credential reference unavailable"),
        ManagedSecretChanged => Problem(409, "secret-changed", "Credential changed concurrently"),
        ManagedSecretUnavailable => Problem(409, "secret-unavailable", "Credential unavailable"),
        SeaweedFSRevisionChanged changed => Problem(
            412,
            "revision-changed",
            "SeaweedFS instance changed after you read it",
            ("seaweedFSId", changed.SeaweedFSId)),
        SeaweedFSUpdateConflict conflict => Problem(
            409,
            "concurrent-change",
            "SeaweedFS instance changed concurrently",
            ("seaweedFSId", conflict.SeaweedFSId)),
        SeaweedFSUpdateUnavailable unavailable => Problem(
            409,
            "update-unavailable",
            "SeaweedFS instance cannot be updated in its current lifecycle",
            ("seaweedFSId", unavailable.SeaweedFSId)),
        SeaweedFSRestoreUnavailable unavailable => Problem(
            409,
            "restore-unavailable",
            "SeaweedFS instance is not being deleted, or can no longer be restored",
            ("seaweedFSId", unavailable.SeaweedFSId)),
        SeaweedFSEraseUnavailable unavailable => Problem(
            409,
            "erase-unavailable",
            "SeaweedFS instance is not deleted, so it cannot be erased",
            ("seaweedFSId", unavailable.SeaweedFSId)),
        SeaweedFSConnectionsNotConfirmed unconfirmed => Problem(
            409,
            "connections-not-confirmed",
            "Read and confirm the connections that this deletion removes",
            ("seaweedFSId", unconfirmed.SeaweedFSId)),
        SeaweedFSFixedFieldChanged changed => Problem(
            422,
            "fixed-after-creation",
            "This field of a SeaweedFS instance is fixed after creation",
            ("field", FieldOf(changed.Field)),
            ("seaweedFSId", changed.SeaweedFSId)),
        SeaweedFSGitOwnedConfiguration owned => Problem(
            409,
            "git-owned-configuration",
            "SeaweedFS configuration is managed by GitOps",
            ("seaweedFSId", owned.SeaweedFSId)),
        QuotaExecutionError quota => MapExecutionError(quota),
        ActorDeclined declined => MapActorDeclined(declined),
    };

    public static HttpProblem Problem(
        int status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        status,
        PoleProblemTypeId.FromCode("seaweedfs." + code),
        title,
        "seaweedfs." + code,
        extensions: extensions.Length == 0
            ? null
            : extensions.ToDictionary(extension => extension.Name, extension => extension.Value));

    private static string FieldOf(SeaweedFSReference reference) => reference switch
    {
        SeaweedFSReference.IsolationScope => "placement.isolationScope",
        SeaweedFSReference.ComputeProfile => "placement.computeProfile",
        SeaweedFSReference.StorageProfile => "storage.profile",
        SeaweedFSReference.MetadataPostgres => "metadata.postgresCluster",
        _ => throw new ArgumentOutOfRangeException(nameof(reference)),
    };

    private static string FieldOf(SeaweedFSFixedField field) => field switch
    {
        SeaweedFSFixedField.Mode => "mode",
        SeaweedFSFixedField.StorageSize => "storage.sizeGb",
        SeaweedFSFixedField.StorageProfile => "storage.profile",
        SeaweedFSFixedField.ComputeProfile => "placement.computeProfile",
        SeaweedFSFixedField.MetadataPostgres => "metadata.postgresCluster",
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };
}
