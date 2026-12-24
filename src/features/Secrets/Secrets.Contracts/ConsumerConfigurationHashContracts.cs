// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Secrets.Contracts;

/// <param name="Values">Plain configuration values by the name the consumer sees.</param>
/// <param name="SecretKeys">
///     Keys that <see cref="EnsureConsumerSecretProjections" /> returned for this consumer, by the name it sees.
/// </param>
public sealed record ConsumerConfigurationHashRequest(
    string TenantId,
    ResourceTypeId ConsumerType,
    string ConsumerId,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyDictionary<string, ConsumerSecretProjectionKey> SecretKeys
)
{
    public override string ToString() => "ConsumerConfigurationHashRequest([REDACTED])";
}

public sealed record ConsumerConfigurationHash(
    string Value
);

public sealed record ConsumerConfigurationHashUnavailable;

public union ComputeConsumerConfigurationHashOutcome(ConsumerConfigurationHash, ConsumerConfigurationHashUnavailable);

/// <summary>
///     Hashes the values that a consumer loads by reference, so that a workload can tell when one of them changed. The
///     hash uses a key of the tenant that never leaves Secrets: it does not let a reader of the workload guess a value.
/// </summary>
public delegate Task<ComputeConsumerConfigurationHashOutcome> ComputeConsumerConfigurationHash(
    ConsumerConfigurationHashRequest request,
    CancellationToken ct);
