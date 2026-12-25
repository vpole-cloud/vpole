// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Kubernetes;

/// <summary>
/// Runs the API contract that <see cref="FakeKubernetesApi"/> promises against the selected lab target.
/// </summary>
[Collection(KubernetesLabCollection.Name)]
[Trait(TestTraits.Layer, TestTraits.Layers.Kubernetes)]
[Trait(TestTraits.Concern, "ApiContract")]
[Trait(TestTraits.Scope, TestTraits.Scopes.SingleCluster)]
[Trait(TestTraits.Feature, "KubernetesLab")]
public sealed class KubernetesApiContractTests(
    KubernetesClusterFixture fixture
) : KubernetesApiContract, IAsyncLifetime
{
    private string? _namespace;
    private string? _uid;

    protected override IKubernetes Client => fixture.Client;
    protected override string Namespace => _namespace!;

    public async Task InitializeAsync()
    {
        await EnsureSampleDefinitionAsync();
        var name = fixture.Identity.CreateNamespaceName("api");
        var created = await fixture.Client.CoreV1.CreateNamespaceAsync(
            new V1Namespace
            {
                Metadata = new V1ObjectMeta
                {
                    Name = name,
                    Labels = new Dictionary<string, string>(fixture.Identity.NamespaceLabels, StringComparer.Ordinal),
                },
            });
        (_namespace, _uid) = (name, created.Metadata.Uid);
    }

    /// <summary>
    /// Installs the custom resource that the contract uses. Runs from several worktrees share the cluster, so the
    /// definition stays installed and an existing one is reused.
    /// </summary>
    private async Task EnsureSampleDefinitionAsync()
    {
        const string name = $"{SamplePlural}.{SampleGroup}";
        try
        {
            await fixture.Client.ApiextensionsV1.CreateCustomResourceDefinitionAsync(
                new V1CustomResourceDefinition
                {
                    Metadata = new V1ObjectMeta { Name = name },
                    Spec = new V1CustomResourceDefinitionSpec
                    {
                        Group = SampleGroup,
                        Scope = "Namespaced",
                        Names = new V1CustomResourceDefinitionNames
                        {
                            Kind = SampleKind,
                            ListKind = SampleKind + "List",
                            Plural = SamplePlural,
                            Singular = SampleKind.ToLowerInvariant(),
                        },
                        Versions =
                        [
                            new V1CustomResourceDefinitionVersion
                            {
                                Name = SampleVersion,
                                Served = true,
                                Storage = true,
                                Subresources = new V1CustomResourceSubresources { Status = new object() },
                                Schema = new V1CustomResourceValidation
                                {
                                    OpenAPIV3Schema = new V1JSONSchemaProps
                                    {
                                        Type = "object",
                                        XKubernetesPreserveUnknownFields = true,
                                    },
                                },
                            },
                        ],
                    },
                });
        }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.Conflict)
        {
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var definition = await fixture.Client.ApiextensionsV1.ReadCustomResourceDefinitionAsync(
                name,
                cancellationToken: timeout.Token);
            if (definition.Status?.Conditions?.Any(item => item is { Type: "Established", Status: "True" }) == true)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
        }
    }

    public async Task DisposeAsync()
    {
        if (_namespace is null || _uid is null)
            return;
        if (await OwnedTestNamespace.RequestDeletionAsync(
                fixture.Client,
                _namespace,
                _uid,
                fixture.Identity,
                $"on target '{fixture.Target.Key}'"))
            fixture.TrackNamespaceDeletion(_namespace, _uid);
    }
}
