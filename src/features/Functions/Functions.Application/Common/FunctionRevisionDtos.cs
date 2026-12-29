// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Domain;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.Functions.Application.Common;

public sealed record FunctionRevisionDto(
    string Id,
    string FunctionAppId,
    int RevisionNumber,
    FunctionRevisionSpecDto Spec,
    FunctionRevisionStatus Status,
    DateTimeOffset CreatedAtUtc
);

/// <summary>What a revision runs. A write takes the same values, with the names of the Secrets.</summary>
public sealed record FunctionRevisionSpecDto(
    FunctionImage Image,
    string RuntimeProtocolVersion,
    FunctionConfigurationDto Configuration,
    FunctionResources Resources,
    FunctionScalingPolicy Scaling,
    ImmutableList<FunctionHandlerSpec> Handlers,
    bool InternetAccess
);

public sealed record FunctionConfigurationDto(
    ImmutableDictionary<string, string> EnvironmentVariables,
    ImmutableDictionary<string, FunctionSecretReferenceDto> SecretReferences
);

/// <param name="Secret">The name of the Secret; null when it no longer exists.</param>
public sealed record FunctionSecretReferenceDto(
    string SecretId,
    string? Secret,
    string Key
);

/// <summary>Describes revisions of one tenant with the names of their Secrets, which one query reads.</summary>
public sealed class DescribeFunctionRevisions(
    LoadSecretNames loadSecretNames
)
{
    public async Task<IReadOnlyList<FunctionRevisionDto>> InvokeAsync(
        string tenantId,
        IReadOnlyList<FunctionRevision> revisions,
        CancellationToken cancellationToken)
    {
        var names = await loadSecretNames(
            tenantId,
            revisions.SelectMany(revision => FunctionSecretReferences.From(revision.Spec.Configuration))
                .Select(reference => reference.SecretId)
                .ToHashSet(StringComparer.Ordinal),
            cancellationToken);
        return revisions.Select(revision => Describe(revision, names)).ToArray();
    }

    private static FunctionRevisionDto Describe(
        FunctionRevision revision,
        IReadOnlyDictionary<string, string> secretNames)
    {
        var spec = revision.Spec;
        return new FunctionRevisionDto(
            revision.Id,
            revision.FunctionAppId,
            revision.RevisionNumber,
            new FunctionRevisionSpecDto(
                spec.Image,
                spec.RuntimeProtocolVersion,
                new FunctionConfigurationDto(
                    spec.Configuration.EnvironmentVariables,
                    spec.Configuration.SecretReferences.ToImmutableDictionary(
                        entry => entry.Key,
                        entry => new FunctionSecretReferenceDto(
                            entry.Value.SecretId,
                            secretNames.GetValueOrDefault(entry.Value.SecretId),
                            entry.Value.Key),
                        StringComparer.Ordinal)),
                spec.Resources,
                spec.Scaling,
                spec.Handlers,
                spec.InternetAccess),
            revision.Status,
            revision.CreatedAtUtc);
    }
}
