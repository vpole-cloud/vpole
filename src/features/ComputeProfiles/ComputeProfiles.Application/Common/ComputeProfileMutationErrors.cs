// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ComputeProfiles.Application.Common;

public sealed record SelectedComputeProfileTenantsNotFound(
    IReadOnlyList<string> TenantIds
);

public sealed record ComputeProfileTargetMappingsInvalid(
    IReadOnlyDictionary<string, string[]> Errors
)
{
    /// <summary>The request field that the errors of this record name.</summary>
    internal const string Field = nameof(ComputeProfileMutationRequestBody.TargetMappings);

    /// <summary>The request changes mappings that the profile already has.</summary>
    public static ComputeProfileTargetMappingsInvalid Changed(IEnumerable<string> deploymentTargetIds) => new(
        new Dictionary<string, string[]>
        {
            [Field] = deploymentTargetIds.Select(id =>
                    $"The mapping for deployment target '{id}' cannot change. Create another profile for new values.")
                .ToArray(),
        });
}

public sealed record DefaultComputeProfileCannotBeDemoted(
    string ComputeProfileId
);

public sealed record ComputeProfileRevisionConflict(
    string ComputeProfileId
);
