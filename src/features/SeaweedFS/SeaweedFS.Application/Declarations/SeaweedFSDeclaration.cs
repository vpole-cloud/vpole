// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Declarations;

public sealed record SeaweedFSPinnedProfile(
    string Name,
    long Revision
);

public sealed record SeaweedFSDeclarationPlacement(
    string DeploymentTarget,
    SeaweedFSPinnedProfile ComputeProfile,
    string? IsolationScope
);

public sealed record SeaweedFSDeclarationStorage(
    int SizeGb,
    SeaweedFSPinnedProfile Profile
);

/// <summary>Selects an existing synchronous HA PostgreSQL cluster for replicated filer metadata.</summary>
public sealed record SeaweedFSDeclarationMetadata(
    string PostgresCluster
);

/// <summary>
/// Repository schema of a SeaweedFS instance. Buckets, credentials and their rotation stay manual operations.
/// </summary>
public sealed record SeaweedFSDeclaration
{
    public required string ResourceGroup { get; init; }
    public required SeaweedFSDeclarationPlacement Placement { get; init; }
    public required string Mode { get; init; }
    public required SeaweedFSDeclarationStorage Storage { get; init; }
    public SeaweedFSDeclarationMetadata? Metadata { get; init; }
    public string[] Tags { get; init; } = [];

    public SeaweedFSMode DomainMode => Enum.Parse<SeaweedFSMode>(Mode, ignoreCase: false);
}

public enum SeaweedFSDeclarationError
{
    AcceptedSnapshotRequired,
    ResourceDeleting,
    ResourceGroupUnavailable,
    IsolationScopeUnavailable,
    DeploymentTargetUnavailable,
    ComputeProfileUnavailable,
    RuntimeClassUnsupported,
    StorageProfileUnavailable,
    MetadataPostgresUnavailable,
    MetadataPostgresIneligible,
    PlacementUnavailable,
    ResourceRegistrationUnavailable,
    CredentialUnavailable,
    QuotaUnavailable,
    ExplicitAdoptionRequired,
    UnexpectedOperation,
}

public sealed record SeaweedFSDeclarationRejected(
    SeaweedFSDeclarationError Reason
) : IDeclarationFailure;

internal static class SeaweedFSDeclarations
{
    public const string Kind = SeaweedFSResourceDeployment.GitOpsKind;
    public const string ModeField = "spec.mode";
    public const string MetadataField = "spec.metadata";
    public const string MetadataPostgresField = "spec.metadata.postgresCluster";
    public static ResourceTypeId ResourceType => SeaweedFSResourceDeployment.ResourceType;

    public static string DescribeFailure(IDeclarationFailure failure) => failure switch
    {
        SeaweedFSDeclarationRejected rejected when Enum.IsDefined(rejected.Reason) => rejected.Reason.ToString(),
        SeaweedFSDeclarationRejected => throw new ArgumentOutOfRangeException(nameof(failure)),
        _ => throw new ArgumentException("The failure belongs to another declaration provider.", nameof(failure)),
    };

    public static JsonElement NormalizeAndValidate(JsonElement spec)
    {
        var value = DeclarationJson.Read<SeaweedFSDeclaration>(spec);
        DeclarationJson.Require(DeclarationNames.Valid(value.ResourceGroup), DeclarationFieldPaths.ResourceGroup);
        DeclarationJson.Require(value.Placement is not null, DeclarationFieldPaths.Placement);
        DeclarationJson.Require(
            DeclarationNames.Valid(value.Placement.DeploymentTarget),
            DeclarationFieldPaths.PlacementDeploymentTarget);
        DeclarationJson.Require(
            value.Placement.IsolationScope is null || (DeclarationNames.Valid(value.Placement.IsolationScope) &&
                value.Placement.IsolationScope != "default"),
            DeclarationFieldPaths.PlacementIsolationScope);
        DeclarationJson.Require(
            ValidProfile(value.Placement.ComputeProfile),
            DeclarationFieldPaths.PlacementComputeProfile);
        DeclarationJson.Require(
            value.Mode is nameof(SeaweedFSMode.SingleNode) or nameof(SeaweedFSMode.Replicated),
            ModeField);
        DeclarationJson.Require(
            value.Storage is not null && value.Storage.SizeGb is >= 1 and <= SeaweedFSStorage.MaximumSizeGb,
            DeclarationFieldPaths.StorageSizeGb);
        DeclarationJson.Require(ValidProfile(value.Storage.Profile), DeclarationFieldPaths.StorageProfile);
        // Existing PostgreSQL metadata replaces the dedicated CNPG cluster of a replicated instance only.
        DeclarationJson.Require(
            value.Metadata is null || value.DomainMode == SeaweedFSMode.Replicated,
            MetadataField);
        DeclarationJson.Require(
            value.Metadata is null || DeclarationNames.Valid(value.Metadata.PostgresCluster),
            MetadataPostgresField);
        DeclarationJson.Require(
            value.Tags is not null && value.Tags.All(tag => !string.IsNullOrWhiteSpace(tag) && tag.Length <= 30),
            DeclarationFieldPaths.Tags);
        return DeclarationJson.Write(
            value with
            {
                Tags = value.Tags.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            });
    }

    public static DeclarationFacts Facts(JsonElement spec)
    {
        var value = DeclarationJson.Read<SeaweedFSDeclaration>(spec);
        return new DeclarationFacts(
            new ResourceAddress("ResourceGroup", value.ResourceGroup),
            [],
            [
                .. value.Placement.IsolationScope is { } scope
                    ? new[]
                    {
                        new DeclaredReference(
                            new ResourceAddress("IsolationScope", scope),
                            DeclarationFieldPaths.PlacementIsolationScope)
                    }
                    : [],
                .. value.Metadata is { } metadata
                    ? new[] { new DeclaredReference(PostgresAddress(metadata), MetadataPostgresField) }
                    : [],
            ],
            [],
            [],
            // Eligible metadata clusters are tenant-wide; admission checks the target and synchronous HA.
            ReferencesShareScope: false);
    }

    public static IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec)
    {
        var value = DeclarationJson.Read<SeaweedFSDeclaration>(spec);
        return
        [
            new DeclarationStep(
                DeclarationPhase.Prepare,
                [
                    new DeclarationDependency(
                        new ResourceAddress("ResourceGroup", value.ResourceGroup),
                        DeclarationPhase.Prepare),
                    .. value.Placement.IsolationScope is { } scope
                        ? new DeclarationDependency[]
                            { new(new ResourceAddress("IsolationScope", scope), DeclarationPhase.Prepare) }
                        : [],
                ]),
            new DeclarationStep(
                DeclarationPhase.Configure,
                [
                    new DeclarationDependency(address, DeclarationPhase.Prepare),
                    // The metadata database is claimed when the instance is activated.
                    .. value.Metadata is { } metadata
                        ? new DeclarationDependency[] { new(PostgresAddress(metadata), DeclarationPhase.Configure) }
                        : [],
                ]),
        ];
    }

    public static ResourceAddress PostgresAddress(SeaweedFSDeclarationMetadata metadata) =>
        new("PostgresCluster", metadata.PostgresCluster);

    private static bool ValidProfile(SeaweedFSPinnedProfile? profile) =>
        profile is not null && DeclarationNames.Valid(profile.Name) && profile.Revision > 0;

    internal static DeclarationReadBlocked Blocked(SeaweedFSDeclarationError reason) =>
        new(new SeaweedFSDeclarationRejected(reason));
}
