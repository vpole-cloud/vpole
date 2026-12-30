// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Features.DeploymentTargets.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<NetworkPolicyEnforcementStatus>))]
public enum NetworkPolicyEnforcementStatus
{
    Unknown,
    Supported,
    Unsupported,
}

[JsonConverter(typeof(JsonStringEnumConverter<NetworkPolicyReadiness>))]
public enum NetworkPolicyReadiness
{
    EnforcementRequired,
    EnforcementAttested,
    IsolationNotEnforced,
}

[JsonConverter(typeof(JsonStringEnumConverter<NetworkPolicyReason>))]
public enum NetworkPolicyReason
{
    EnforcementNotEstablished,
    WriterPermissionsMissing,
    OperatorAttestedSupported,
    OperatorAttestedUnsupported,
}

[JsonConverter(typeof(JsonStringEnumConverter<NetworkPolicyEvidenceSource>))]
public enum NetworkPolicyEvidenceSource
{
    None,
    OperatorAttestation,
}

/// <param name="Enforcement">What the platform administrator has attested.</param>
/// <param name="Readiness">Whether workloads may be placed.</param>
/// <param name="Reason">Why the readiness is what it is.</param>
/// <param name="LastCheckedAtUtc">The time of the attestation.</param>
/// <param name="EvidenceSource">Where the evidence comes from.</param>
/// <param name="OverrideEnabled">Whether workloads are accepted without enforcement.</param>
/// <param name="EnforcedFromPodStart">
///     A platform administrator has confirmed that policies are in effect before a pod starts.
/// </param>
public sealed record DeploymentTargetNetworkPolicyDto(
    NetworkPolicyEnforcementStatus Enforcement,
    NetworkPolicyReadiness Readiness,
    NetworkPolicyReason Reason,
    DateTime? LastCheckedAtUtc,
    NetworkPolicyEvidenceSource EvidenceSource,
    bool OverrideEnabled,
    bool EnforcedFromPodStart
)
{
    public static DeploymentTargetNetworkPolicyDto Unknown { get; } = new(
        NetworkPolicyEnforcementStatus.Unknown,
        NetworkPolicyReadiness.EnforcementRequired,
        NetworkPolicyReason.EnforcementNotEstablished,
        null,
        NetworkPolicyEvidenceSource.None,
        OverrideEnabled: false,
        EnforcedFromPodStart: false);

    [JsonIgnore]
    public bool AllowsWorkloads =>
        Readiness is NetworkPolicyReadiness.EnforcementAttested or NetworkPolicyReadiness.IsolationNotEnforced;

    /// <summary>
    ///     Whether the pods of web services, functions and Redis wait for their policy before they start. Without attested
    ///     enforcement no policy may ever take effect, so they would wait forever; the administrator has accepted open
    ///     pods there.
    /// </summary>
    [JsonIgnore]
    public bool PodsWaitForPolicy => Readiness is NetworkPolicyReadiness.EnforcementAttested && !EnforcedFromPodStart;
}
