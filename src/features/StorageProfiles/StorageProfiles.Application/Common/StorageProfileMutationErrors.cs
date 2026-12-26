// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.StorageProfiles.Application.Endpoints;

namespace Pole.Features.StorageProfiles.Application.Common;

public sealed record StorageProfileTargetMappingsInvalid(
    IReadOnlyDictionary<string, string[]> Errors
)
{
    /// <summary>The request field that the errors of this record name.</summary>
    internal const string Field
        = $"{nameof(UpdateStorageProfileRequest.Body)}.{nameof(StorageProfileMutationRequestBody.TargetMappings)}";

    /// <summary>The request changes mappings that the profile already has.</summary>
    public static StorageProfileTargetMappingsInvalid Changed(IEnumerable<string> deploymentTargetIds) => new(
        new Dictionary<string, string[]>
        {
            [Field] = deploymentTargetIds.Select(id =>
                    $"The mapping for deployment target '{id}' cannot change. Create another profile for new values.")
                .ToArray(),
        });
}

public sealed record StorageProfileRevisionConflict(
    string StorageProfileId
);

public sealed record StorageProfileTechnicalNameConflict(
    string TechnicalName
);
