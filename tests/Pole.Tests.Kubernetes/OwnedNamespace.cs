// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Testing;

namespace Pole.Tests.Kubernetes;

internal sealed record OwnedNamespace(
    string Name,
    string Uid,
    TestRunIdentity Identity
);

internal static class OwnedNamespaceManager
{
    public static async Task<OwnedNamespace> CreateAsync(
        IKubernetes client,
        string name,
        TestRunIdentity identity,
        CancellationToken cancellationToken = default)
    {
        var created = await client.CoreV1.CreateNamespaceAsync(
            new V1Namespace
            {
                Metadata = new V1ObjectMeta
                {
                    Name = name,
                    Labels = new Dictionary<string, string>(identity.NamespaceLabels, StringComparer.Ordinal),
                },
            },
            cancellationToken: cancellationToken);
        return new OwnedNamespace(name, created.Metadata.Uid, identity);
    }

    public static Task<OwnedNamespace> CreateTrackedAsync(
        TestResourceCleanupGroup cleanupGroup,
        IKubernetes client,
        string name,
        TestRunIdentity identity,
        CancellationToken cancellationToken = default) => cleanupGroup.CreateAsync(
        $"delete owned namespace '{name}'",
        token => CreateAsync(client, name, identity, token),
        (owned, token) => DeleteAsync(client, owned, token),
        cancellationToken);

    public static Task DeleteAsync(
        IKubernetes client,
        OwnedNamespace owned,
        CancellationToken cancellationToken = default) => OwnedTestNamespace.DeleteAsync(
        client,
        owned.Name,
        owned.Uid,
        owned.Identity,
        $"at '{client.BaseUri.Host}:{client.BaseUri.Port}'",
        TimeSpan.FromMinutes(1),
        cancellationToken: cancellationToken);
}
