// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.SeaweedFS.Application.Declarations;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSDeclarationTests
{
    [Fact]
    public void Normalization_sorts_and_deduplicates_tags()
    {
        var normalized = SeaweedFSDeclarations.NormalizeAndValidate(Spec(tags: "\"b\", \"a\", \"b\""));

        Assert.Equal(["a", "b"], DeclarationJson.Read<SeaweedFSDeclaration>(normalized).Tags);
    }

    [Theory]
    [InlineData("SingleNode", "{ \"postgresCluster\": \"shared\" }", "spec.metadata")]
    [InlineData("Replicated", "{ \"postgresCluster\": \"Not_A_Name\" }", "spec.metadata.postgresCluster")]
    [InlineData("Clustered", null, "spec.mode")]
    public void Validation_rejects_invalid_topology(string mode, string? metadata, string field)
    {
        var error = Assert.Throws<DeclarationSchemaException>(() =>
            SeaweedFSDeclarations.NormalizeAndValidate(Spec(mode, metadata)));

        Assert.Equal(field, error.Field);
    }

    [Fact]
    public void Validation_rejects_storage_beyond_the_instance_limit()
    {
        var error = Assert.Throws<DeclarationSchemaException>(() =>
            SeaweedFSDeclarations.NormalizeAndValidate(Spec(sizeGb: 16_385)));

        Assert.Equal(DeclarationFieldPaths.StorageSizeGb, error.Field);
    }

    [Fact]
    public void Existing_metadata_references_its_cluster_across_groups_and_waits_for_its_configuration()
    {
        var spec = SeaweedFSDeclarations.NormalizeAndValidate(
            Spec("Replicated", "{ \"postgresCluster\": \"shared\" }", scope: "private"));
        var address = new ResourceAddress(SeaweedFSDeclarations.Kind, "media");

        var facts = SeaweedFSDeclarations.Facts(spec);
        var steps = SeaweedFSDeclarations.Steps(address, spec);

        Assert.False(facts.ReferencesShareScope);
        Assert.Contains(
            facts.References,
            item => item.Target == new ResourceAddress("PostgresCluster", "shared"));
        Assert.Contains(
            facts.References,
            item => item.Target == new ResourceAddress("IsolationScope", "private"));
        var configure = Assert.Single(steps, item => item.Phase == DeclarationPhase.Configure);
        Assert.Contains(
            new DeclarationDependency(new ResourceAddress("PostgresCluster", "shared"), DeclarationPhase.Configure),
            configure.Dependencies);
        var prepare = Assert.Single(steps, item => item.Phase == DeclarationPhase.Prepare);
        Assert.DoesNotContain(prepare.Dependencies, item => item.Resource.Kind == "PostgresCluster");
    }

    [Fact]
    public void Failures_are_described_by_their_stable_reason()
    {
        Assert.Equal(
            "RuntimeClassUnsupported",
            SeaweedFSDeclarations.DescribeFailure(
                new SeaweedFSDeclarationRejected(SeaweedFSDeclarationError.RuntimeClassUnsupported)));
    }

    private static JsonElement Spec(
        string mode = "SingleNode",
        string? metadata = null,
        string? scope = null,
        int sizeGb = 10,
        string tags = "\"production\"") => JsonDocument.Parse(
            $$"""
              {
                "resourceGroup": "objects",
                "placement": {
                  "deploymentTarget": "lab",
                  "computeProfile": { "name": "small", "revision": 1 }
                  {{(scope is null ? "" : $", \"isolationScope\": \"{scope}\"")}}
                },
                "mode": "{{mode}}",
                "storage": { "sizeGb": {{sizeGb}}, "profile": { "name": "disk", "revision": 1 } },
                {{(metadata is null ? "" : $"\"metadata\": {metadata},")}}
                "tags": [{{tags}}]
              }
              """)
        .RootElement;
}
