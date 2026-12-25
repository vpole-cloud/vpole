// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitOps.Compiler;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using MongoReplicaSetFixture = Pole.Tests.Integration.Infrastructure.MongoReplicaSetFixture;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A wrong manifest is reported to its author and never leaves the compiler as an exception.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ManifestSchemaTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private ManifestCompiler Compiler => Services.GetRequiredService<ManifestCompiler>();

    [Theory]
    [InlineData("resource-connection.yaml", "source", "spec.source")]
    [InlineData("resource-connection.yaml", "destination", "spec.destination")]
    [InlineData("secret-binding-web.yaml", "consumer", "spec")]
    public void Reference_without_a_kind_is_reported_at_its_field(string example, string reference, string field)
    {
        var file = ReadExample("full").Single(item => item.Path == $"manifests/{example}");
        var declaration = Assert.Single(Compiler.Compile([file]).Declarations);
        var spec = JsonNode.Parse(declaration.Spec.GetRawText())!;
        spec[reference]!.AsObject().Remove("kind");

        foreach (var snapshot in new[]
                 {
                     Compile(declaration.Address.Kind, declaration.Address.Name, spec),
                     Restore(declaration.Address.Kind, declaration.Address.Name, spec),
                 })
        {
            var diagnostic = Assert.Single(snapshot.Diagnostics);
            Assert.Equal(("InvalidDeclaration", field), (diagnostic.Code, diagnostic.Field));
        }
    }

    private CompiledSnapshot Compile(string kind, string name, JsonNode spec) => Compiler.Compile(
    [
        new ManifestFile(
            "manifest.yaml",
            new JsonObject
            {
                ["apiVersion"] = ManifestCompiler.ApiVersion,
                ["kind"] = kind,
                ["metadata"] = new JsonObject { ["name"] = name },
                ["spec"] = spec.DeepClone(),
            }.ToJsonString()),
    ]);

    private CompiledSnapshot Restore(string kind, string name, JsonNode spec) => Compiler.Restore(
        ManifestCompiler.ApiVersion,
        [new AcceptedManifestDeclaration(kind, name, spec.ToJsonString())]);
}
