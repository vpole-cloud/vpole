// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.Secrets.Contracts;

public sealed record ConsumerSecretAccessRequest(
    string TenantId,
    string ResourceGroupId,
    string IsolationScopeId,
    ResourceTypeId ConsumerType,
    string ConsumerId,
    string SecretId,
    ImmutableArray<string> Keys
);

public sealed record ConsumerSecretAccessReleaseRequest(
    string TenantId,
    ResourceTypeId ConsumerType,
    string ConsumerId,
    string SecretId
);

public sealed record ConsumerSecretValues(
    ImmutableDictionary<string, string> Values
)
{
    public override string ToString() => "ConsumerSecretValues([REDACTED])";
}

public sealed record ConsumerSecretAccessDenied;

public sealed record ConsumerSecretAccessGranted;

/// <summary>The Secret is the right one, but it holds no value for these of the requested keys.</summary>
public sealed record ConsumerSecretKeysMissing(
    ImmutableArray<string> Keys
);

public union GrantConsumerSecretAccessOutcome(
    ConsumerSecretAccessGranted,
    ConsumerSecretKeysMissing,
    ConsumerSecretAccessDenied);

/// <summary>The consumer holds no grant on the Secret, also when it held none before.</summary>
public sealed record ConsumerSecretAccessReleased;

public union ReleaseConsumerSecretAccessOutcome(ConsumerSecretAccessReleased, ConsumerSecretAccessDenied);

public union ReadConsumerSecretValuesOutcome(
    ConsumerSecretValues,
    ConsumerSecretAccessDenied,
    ManagedSecretEncryptionUnavailable);

/// <summary>Grants selected keys to a registered consumer in the caller-owned resource transaction.</summary>
public delegate Task<GrantConsumerSecretAccessOutcome> GrantConsumerSecretAccess(
    ConsumerSecretAccessRequest request,
    IClientSessionHandle session,
    CancellationToken ct);

/// <summary>Reads only the current keys authorized by the consumer's registered purpose and grant.</summary>
public delegate Task<ReadConsumerSecretValuesOutcome> ReadConsumerSecretValues(
    ConsumerSecretAccessRequest request,
    CancellationToken ct);

/// <summary>
///     Withdraws the consumer's own grant in the caller-owned resource transaction, so it can be granted other keys or
///     another Secret. A binding that a Git source owns is denied.
/// </summary>
public delegate Task<ReleaseConsumerSecretAccessOutcome> ReleaseConsumerSecretAccess(
    ConsumerSecretAccessReleaseRequest request,
    IClientSessionHandle session,
    CancellationToken ct);
