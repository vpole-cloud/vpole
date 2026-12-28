// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.DeploymentTargets.Application.Admission;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

public sealed class DeploymentTargetNetworkPolicyTests
{
    [Theory]
    [InlineData(NetworkPolicyEnforcement.Unknown, false, NetworkPolicyReadiness.EnforcementRequired, false)]
    [InlineData(NetworkPolicyEnforcement.Unsupported, false, NetworkPolicyReadiness.EnforcementRequired, false)]
    [InlineData(NetworkPolicyEnforcement.Supported, false, NetworkPolicyReadiness.EnforcementAttested, true)]
    [InlineData(NetworkPolicyEnforcement.Unknown, true, NetworkPolicyReadiness.IsolationNotEnforced, true)]
    [InlineData(NetworkPolicyEnforcement.Unsupported, true, NetworkPolicyReadiness.IsolationNotEnforced, true)]
    public void AdmissionAndProjection_AgreeWithoutClaimingIsolation(
        NetworkPolicyEnforcement enforcement,
        bool allow,
        NetworkPolicyReadiness readiness,
        bool admitted)
    {
        var target = Target();
        target = Attest(target, enforcement, allow);
        var dto = target.ToNetworkPolicyDto();
        Assert.Equal(readiness, dto.Readiness);
        Assert.Equal(enforcement.ToString(), dto.Enforcement.ToString());
        Assert.Equal(NetworkPolicyEvidenceSource.OperatorAttestation, dto.EvidenceSource);
        Assert.Equal(target.CreatedAtUtc, dto.LastCheckedAtUtc);
        Assert.Equal(admitted, DeploymentTargetAdmissionSupport.AdmitForWorkload(target) is DeploymentTargetLookupDto);
        Assert.Equal(
            admitted,
            DeploymentTargetAdmissionSupport.AdmitDefaultForNewWorkload(target) is DeploymentTargetLookupDto);
    }

    [Fact]
    public void HealthyApiAndNamespacePermissions_AreNotEnforcementEvidence()
    {
        var target = Target();
        Assert.Equal(NetworkPolicyEnforcementStatus.Unknown, target.ToNetworkPolicyDto().Enforcement);
        Assert.Equal(NetworkPolicyEvidenceSource.None, target.ToNetworkPolicyDto().EvidenceSource);
        Assert.IsType<DeploymentTargetWorkloadAdmissionError>(
            DeploymentTargetAdmissionSupport.AdmitForWorkload(target).Value);
    }

    [Fact]
    public void AttestationIsPerTarget_AndInvalidatedByCredentialOrClusterChanges()
    {
        var first = Attest(Target(), NetworkPolicyEnforcement.Supported, false);
        var second = Target();
        Assert.Equal(NetworkPolicyEnforcementStatus.Unknown, second.ToNetworkPolicyDto().Enforcement);
        var rotated = first.ReplaceConnectionCredential(
            first.ClusterIdentity,
            DeploymentTargetConnectionFactory.CreateInCluster(2),
            first.UpdatedAtUtc.AddMinutes(1));
        Assert.Equal(NetworkPolicyEnforcementStatus.Unknown, rotated.ToNetworkPolicyDto().Enforcement);
        Assert.Equal(NetworkPolicyReadiness.EnforcementRequired, rotated.ToNetworkPolicyDto().Readiness);
        Assert.Equal(
            NetworkPolicyEnforcementStatus.Unknown,
            (first with { ClusterIdentity = second.ClusterIdentity }).ToNetworkPolicyDto().Enforcement);
        var overridden = Attest(first, NetworkPolicyEnforcement.Unsupported, true);
        Assert.False((overridden with { Connection = rotated.Connection }).ToNetworkPolicyDto().OverrideEnabled);
    }

    [Fact]
    public void AttestationOwnsEvidenceAndAdvancesBothConfigurationRevisions()
    {
        var target = Target();
        var checkedAtUtc = target.UpdatedAtUtc.AddMinutes(1);
        var attested = target.AttestNetworkPolicy(NetworkPolicyEnforcement.Supported, false, null, checkedAtUtc);
        var evidence = Assert.IsType<AttestedNetworkPolicy>(attested.WorkloadConfiguration.NetworkPolicy);

        Assert.IsType<UnattestedNetworkPolicy>(target.WorkloadConfiguration.NetworkPolicy);
        Assert.Equal(target.ClusterIdentity, evidence.ClusterIdentity);
        Assert.Equal(target.Connection.Version, evidence.ConnectionVersion);
        Assert.Equal(checkedAtUtc, evidence.LastCheckedAtUtc);
        Assert.Equal(target.Revision + 1, attested.Revision);
        Assert.Equal(target.WorkloadConfiguration.Revision + 1, attested.WorkloadConfiguration.Revision);
        Assert.Equal(checkedAtUtc, attested.UpdatedAtUtc);
        Assert.Throws<ArgumentException>(() => target.AttestNetworkPolicy(
            NetworkPolicyEnforcement.Supported,
            false,
            null,
            target.UpdatedAtUtc.AddSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => target.AttestNetworkPolicy(
            (NetworkPolicyEnforcement)99,
            false,
            null,
            checkedAtUtc));
    }

    [Theory]
    [InlineData(NetworkPolicyEnforcement.Supported, false, null, true)]
    [InlineData(NetworkPolicyEnforcement.Supported, false, false, true)]
    [InlineData(NetworkPolicyEnforcement.Supported, false, true, false)]
    // The override accepts open pods, and a policy that never takes effect would let them wait forever.
    [InlineData(NetworkPolicyEnforcement.Unsupported, true, null, false)]
    [InlineData(NetworkPolicyEnforcement.Unknown, true, false, false)]
    public void PodsWait_UnlessConfirmedOrNotIsolated(
        NetworkPolicyEnforcement enforcement,
        bool allow,
        bool? fromPodStart,
        bool wait) => Assert.Equal(
        wait,
        Attest(Target(), enforcement, allow, fromPodStart).ToLookupDto().NetworkPolicy.PodsWaitForPolicy);

    [Fact]
    public void ConfirmationFromPodStart_BelongsToTheClusterAndNotToItsCredential()
    {
        var confirmed = Attest(Target(), NetworkPolicyEnforcement.Supported, false, fromPodStart: true);

        var rotated = confirmed.ReplaceConnectionCredential(
            confirmed.ClusterIdentity,
            DeploymentTargetConnectionFactory.CreateInCluster(2),
            confirmed.UpdatedAtUtc);
        Assert.Equal(NetworkPolicyEnforcementStatus.Unknown, rotated.ToNetworkPolicyDto().Enforcement);
        Assert.True(rotated.ToNetworkPolicyDto().EnforcedFromPodStart);
        Assert.False(
            Attest(rotated, NetworkPolicyEnforcement.Supported, false).ToNetworkPolicyDto().PodsWaitForPolicy);

        var reconfigured = confirmed.Reconfigure(
            "Renamed",
            enabled: true,
            acceptsWorkloads: true,
            DeploymentTargetIngressConfiguration.Create("traefik", "issuer"),
            DeploymentTargetNetworkSources.None,
            DeploymentTargetNetworkDestinations.None,
            confirmed.UpdatedAtUtc);
        Assert.True(reconfigured.WorkloadConfiguration.EnforcedFromPodStart);

        // Another cluster is another target, and nothing of the first one applies to it.
        Assert.False(Target().ToNetworkPolicyDto().EnforcedFromPodStart);
    }

    [Fact]
    public void AClusterStoredWithoutTheConfirmation_IsNotConfirmed()
    {
        var stored = Attest(Target(), NetworkPolicyEnforcement.Supported, false, fromPodStart: true).ToBsonDocument();
        var configuration = stored["WorkloadConfiguration"].AsBsonDocument;
        Assert.True(configuration.Contains("EnforcedFromPodStart"));
        configuration.Remove("EnforcedFromPodStart");

        var target = BsonSerializer.Deserialize<DeploymentTarget>(stored);

        Assert.True(target.ToNetworkPolicyDto().PodsWaitForPolicy);
    }

    [Fact]
    public void ConfirmationFromPodStart_EndsWithTheEnforcement()
    {
        var confirmed = Attest(Target(), NetworkPolicyEnforcement.Supported, false, fromPodStart: true);

        var unsupported = Attest(confirmed, NetworkPolicyEnforcement.Unsupported, true);

        Assert.True(Attest(unsupported, NetworkPolicyEnforcement.Supported, false).ToNetworkPolicyDto()
            .PodsWaitForPolicy);
        Assert.Throws<ArgumentException>(() => Attest(
            confirmed,
            NetworkPolicyEnforcement.Unknown,
            true,
            fromPodStart: true));
    }

    [Fact]
    public void MissingPolicyWriterPermission_BlocksWorkloadsWithoutChangingCniEvidence()
    {
        var attested = Attest(Target(), NetworkPolicyEnforcement.Supported, false);
        var withoutPolicyCreate = attested with
        {
            Capabilities = attested.Capabilities with
            {
                NetworkPolicyCapabilities = new DeploymentTargetNetworkPolicyCapabilities(
                    CanGet: true,
                    CanCreate: false,
                    CanUpdate: true,
                    CanPatch: true,
                    CanDelete: true),
            },
        };

        var readiness = withoutPolicyCreate.ToNetworkPolicyDto();
        Assert.Equal(NetworkPolicyEnforcementStatus.Supported, readiness.Enforcement);
        Assert.Equal(NetworkPolicyReadiness.EnforcementRequired, readiness.Readiness);
        Assert.Equal(NetworkPolicyReason.WriterPermissionsMissing, readiness.Reason);
        Assert.IsType<DeploymentTargetWorkloadAdmissionError>(
            DeploymentTargetAdmissionSupport.AdmitForWorkload(withoutPolicyCreate).Value);
    }

    internal static DeploymentTarget Target()
    {
        var id = ObjectId.GenerateNewId().ToString();
        var now = DateTime.UtcNow;
        return DeploymentTargetFactory.Create(
            "target-" + id,
            "Target",
            $"cluster:{id}",
            DeploymentTargetConnectionFactory.CreateInCluster(1),
            DeploymentTargetHealth.Healthy(1, now),
            DeploymentTargetCapabilities.Observed(
                1,
                now,
                "v1.35.0",
                new DeploymentTargetNamespaceCapabilities(true, true, true, true, true),
                new DeploymentTargetNetworkPolicyCapabilities(true, true, true, true, true)),
            DeploymentTargetWorkloadConfiguration.Create(null, DeploymentTargetNetworkSources.None),
            true,
            true,
            new DeploymentTargetFactory.CreateOptions(id, now));
    }

    internal static DeploymentTarget Attest(
        DeploymentTarget target,
        NetworkPolicyEnforcement enforcement,
        bool allow,
        bool? fromPodStart = null) => target.AttestNetworkPolicy(
        enforcement,
        allow,
        fromPodStart,
        target.UpdatedAtUtc);
}
