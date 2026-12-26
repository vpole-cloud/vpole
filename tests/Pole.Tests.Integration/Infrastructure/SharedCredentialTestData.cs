// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Workloads;

namespace Pole.Tests.Integration.Infrastructure;

internal static class SharedCredentialTestData
{
    /// <summary>
    ///     A credential that a provider manages for its resource. The first binding is of the owner, the second one of
    ///     another consumer.
    /// </summary>
    public static async Task<Secret> InsertAsync(
        IMongoDatabase database,
        ResourceGroup group,
        string ownerType,
        string ownerId)
    {
        var owner = SecretBinding.Create(Id(), ownerType, ownerId, new AllSecretDeployments(), []);
        var other = SecretBinding.Create(Id(), "pole/web-service", Id(), new AllSecretDeployments(), []);
        var id = Id();
        var secret = SecretFactory.CreateMetadata(
                    id,
                    group.TenantId,
                    group.Id,
                    group.DefaultIsolationScopeId,
                    "shared-credential-" + id,
                    "test",
                    [],
                    DateTime.UtcNow)
                .Bind(owner, DateTime.UtcNow)
                .Bind(other, DateTime.UtcNow) with
            {
                Management = new ProviderManagedSecret(
                    ownerType,
                    ownerId,
                    "credentials",
                    owner.Id,
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable),
            };
        await database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);
        return secret;
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
