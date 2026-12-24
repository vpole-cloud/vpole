// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Values;

internal sealed class ConsumerConfigurationHasher(
    IMongoCollection<ConfigurationHashKey> hashKeys,
    LoadSecretVersion loadVersion,
    IEnvelopeEncryptionService encryption,
    TimeProvider clock
)
{
    private const int KeyLength = 32;

    public async Task<ComputeConsumerConfigurationHashOutcome> InvokeAsync(
        ConsumerConfigurationHashRequest request,
        CancellationToken ct)
    {
        var secretValues = await ReadSecretValuesAsync(request, ct);
        if (secretValues is null)
            return new ConsumerConfigurationHashUnavailable();
        var key = await ReadKeyAsync(request.TenantId, ct);
        if (key is null)
            return new ConsumerConfigurationHashUnavailable();
        try
        {
            using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            // Every part carries its length and every group its count, so different inputs cannot read the same.
            Append(hash, "consumer-configuration/1");
            Append(hash, request.ConsumerType.Value);
            Append(hash, request.ConsumerId);
            Append(hash, request.Values);
            Append(hash, secretValues);
            return new ConsumerConfigurationHash(Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private async Task<Dictionary<string, string>?> ReadSecretValuesAsync(
        ConsumerConfigurationHashRequest request,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var secret in request.SecretKeys.GroupBy(pair => (pair.Value.SecretId, pair.Value.AppliedVersion)))
        {
            var version = await loadVersion(request.TenantId, secret.Key.SecretId, secret.Key.AppliedVersion, ct);
            if (version is null || await encryption.DecryptAsync(
                    version.Value,
                    EnvelopeEncryptionContext.ForTenant(
                        request.TenantId,
                        "Secret",
                        secret.Key.SecretId,
                        "values",
                        secret.Key.AppliedVersion),
                    ct) is not byte[] plaintext)
                return null;
            try
            {
                var values = JsonSerializer.Deserialize<Dictionary<string, string>>(plaintext)!;
                foreach (var (name, key) in secret)
                {
                    if (!values.TryGetValue(key.SourceKey, out var value))
                        return null;
                    result.Add(name, value);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        return result;
    }

    private async Task<byte[]?> ReadKeyAsync(string tenantId, CancellationToken ct)
    {
        var context = EnvelopeEncryptionContext.ForTenant(tenantId, "ConfigurationHashKey", tenantId, "key", 1);
        var stored = await hashKeys.Find(ConfigurationHashKeyFilters.ForTenant(tenantId)).FirstOrDefaultAsync(ct);
        if (stored is null)
        {
            var created = RandomNumberGenerator.GetBytes(KeyLength);
            try
            {
                if (await encryption.EncryptAsync(created, context, ct) is not EncryptedValue encrypted)
                    return null;
                await hashKeys.InsertOneAsync(
                    new ConfigurationHashKey(tenantId, tenantId, encrypted, clock.GetUtcNow().UtcDateTime),
                    cancellationToken: ct);
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category ==
                                                        ServerErrorCategory.DuplicateKey)
            {
                // Another worker created the key first. Everyone uses the stored one.
            }
            finally
            {
                CryptographicOperations.ZeroMemory(created);
            }

            stored = await hashKeys.Find(ConfigurationHashKeyFilters.ForTenant(tenantId)).FirstAsync(ct);
        }

        return await encryption.DecryptAsync(stored.Key, context, ct) is byte[] key ? key : null;
    }

    private static void Append(IncrementalHash hash, IReadOnlyDictionary<string, string> values)
    {
        AppendLength(hash, values.Count);
        foreach (var (name, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Append(hash, name);
            Append(hash, value);
        }
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendLength(hash, bytes.Length);
        hash.AppendData(bytes);
        CryptographicOperations.ZeroMemory(bytes);
    }

    private static void AppendLength(IncrementalHash hash, int length)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(buffer, length);
        hash.AppendData(buffer);
    }
}
