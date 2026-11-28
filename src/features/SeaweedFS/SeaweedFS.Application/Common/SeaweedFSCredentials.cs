// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.SeaweedFS.Application.Common;

public static class SeaweedFSCredentials
{
    public const string AdminPurpose = "admin";
    public const string AccessKey = "accessKey";
    public const string SecretKey = "secretKey";
    public static string BucketPurpose(string bucketId) => "bucket:" + bucketId;
    public static ManagedSecretOwner AdminOwner(string serviceId) => new(OwnerType, serviceId, AdminPurpose);

    public static ManagedSecretOwner BucketOwner(string serviceId, string bucketId) => new(
        OwnerType,
        serviceId,
        BucketPurpose(bucketId));

    private static string OwnerType => SeaweedFSResourceDeployment.ResourceType.Value;

    public static PrepareManagedSecretRequest Prepare(
        string tenantId,
        string secretId,
        ManagedSecretOwner owner,
        long version,
        ManagedSecretSharingPolicy sharing) => new(
        tenantId,
        secretId,
        owner,
        $"seaweedfs-{secretId}",
        version,
        new Dictionary<string, string>
        {
            [AccessKey] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            [SecretKey] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        },
        ManagedSecretKubernetesType.Opaque,
        sharing);
}

public sealed record SeaweedFSCredentialsDto(
    string AccessKey,
    string SecretKey
)
{
    public override string ToString() => "SeaweedFSCredentialsDto([REDACTED])";
}
