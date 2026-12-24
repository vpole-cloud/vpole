// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Pole.Encryption;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Encryption services before, during and after a change of the active key encryption key.</summary>
internal sealed class RotationEncryptionScope : IDisposable
{
    private readonly string _directory;
    private readonly LocalKeyFileKeyEncryptionProvider[] _providers;

    private RotationEncryptionScope(
        string directory,
        LocalKeyFileKeyEncryptionProvider[] providers,
        IEnvelopeEncryptionService oldService,
        IEnvelopeEncryptionService rotatingService,
        IEnvelopeEncryptionService newOnlyService)
    {
        _directory = directory;
        _providers = providers;
        OldService = oldService;
        RotatingService = rotatingService;
        NewOnlyService = newOnlyService;
    }

    public IEnvelopeEncryptionService OldService { get; }
    public IEnvelopeEncryptionService RotatingService { get; }
    public IEnvelopeEncryptionService NewOnlyService { get; }

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    public static RotationEncryptionScope Create()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "pole-encryption-rotation-integration",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var oldPath = WriteKey(directory, "old-v1.key");
        var newPath = WriteKey(directory, "new-v2.key");
        var oldProvider = CreateProvider("old", 1, ("old", 1, oldPath));
        var rotatingProvider = CreateProvider("new", 2, ("old", 1, oldPath), ("new", 2, newPath));
        var newOnlyProvider = CreateProvider("new", 2, ("new", 2, newPath));
        return new RotationEncryptionScope(
            directory,
            [oldProvider, rotatingProvider, newOnlyProvider],
            CreateService(oldProvider),
            CreateService(rotatingProvider),
            CreateService(newOnlyProvider));
    }

    private static string WriteKey(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            File.WriteAllText(path, Convert.ToBase64String(key));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return path;
    }

    private static LocalKeyFileKeyEncryptionProvider CreateProvider(
        string activeId,
        int activeVersion,
        params (string Id, int Version, string Path)[] keys) => new(
        Options.Create(
            new LocalKeyFileOptions
            {
                ActiveKeyId = activeId,
                ActiveKeyVersion = activeVersion,
                Keys = keys.Select(key => new LocalKeyFileKeyOptions
                    {
                        Id = key.Id,
                        Version = key.Version,
                        Path = key.Path,
                    })
                    .ToList(),
            }));

    private static IEnvelopeEncryptionService CreateService(LocalKeyFileKeyEncryptionProvider provider) =>
        new EnvelopeEncryptionService(
            [provider],
            Options.Create(
                new EnvelopeEncryptionOptions
                {
                    ActiveProviderId = LocalKeyFileKeyEncryptionProvider.StableProviderId,
                }));
}
