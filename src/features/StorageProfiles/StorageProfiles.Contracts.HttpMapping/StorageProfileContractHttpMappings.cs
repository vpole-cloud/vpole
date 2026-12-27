// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.ASP.Helpers;

namespace Pole.Features.StorageProfiles.Contracts.HttpMapping;

public static class StorageProfileContractHttpMappings
{
    public static IReadOnlyList<HttpProblemMapping> All { get; } = Array.AsReadOnly<HttpProblemMapping>(
        [HttpProblemMapping.For<StorageProfileResolutionError>(MapResolutionError)]);

    public static HttpProblem MapResolutionError(StorageProfileResolutionError error) => error switch
    {
        StorageProfileNotFound notFound => MapNotFound(notFound),
        StorageProfileDisabled disabled => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.disabled",
            "Storage profile is disabled",
            ("storageProfileId", disabled.StorageProfileId)),
        StorageProfileTenantAccessDenied denied => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.tenant-access-denied",
            "Storage profile is unavailable to this tenant",
            ("storageProfileId", denied.StorageProfileId)),
        StorageProfileResourceTypeNotAllowed unavailable => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.resource-type-not-allowed",
            "Storage profile is unavailable for this resource type",
            ("storageProfileId", unavailable.StorageProfileId),
            ("resourceType", unavailable.ResourceType.ToString())),
        StorageProfileSizeNotAllowed size => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.size-not-allowed",
            "Requested storage size is outside the profile limits",
            ("storageProfileId", size.StorageProfileId),
            ("sizeGb", size.SizeGb)),
        StorageProfileDeploymentTargetNotConfigured mapping => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.deployment-target-not-configured",
            "The storage profile is not configured for the cluster",
            ("storageProfileId", mapping.StorageProfileId)),
        StorageProfileStorageClassUnavailable storageClass => Problem(
            HttpStatusCode.UnprocessableEntity,
            "storage-profiles.storage-class-unavailable",
            "Configured Kubernetes storage class is unavailable",
            ("storageProfileId", storageClass.StorageProfileId),
            ("storageClassName", storageClass.StorageClassName)),
        StorageProfileDiscoveryUnavailable unavailable => Problem(
            HttpStatusCode.ServiceUnavailable,
            "storage-profiles.discovery-unavailable",
            "Storage class discovery is unavailable"),
    };

    public static HttpProblem MapNotFound(StorageProfileNotFound notFound) => Problem(
        HttpStatusCode.NotFound,
        "storage-profiles.not-found",
        "Storage profile not found",
        ("storageProfileId", notFound.StorageProfileId));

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
