// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Xunit;

namespace Pole.Features.GitOps.Compiler.Tests;

public sealed class ManifestCompilerTests
{
    private const string Valid = """
                                 apiVersion: gitops.vpole.cloud/v1alpha1
                                 kind: Widget
                                 metadata:
                                   name: demo
                                 spec:
                                   values: {b: second, a: first}
                                 """;

    private static ManifestCompiler Compiler(Func<JsonElement, JsonElement>? normalize = null) =>
        new(new DeclarativeProviderRegistry([new TestProvider(normalize)]));

    private static string Manifest(string spec) =>
        $"{{apiVersion: gitops.vpole.cloud/v1alpha1, kind: Widget, metadata: {{name: demo}}, spec: {spec}}}";

    private static JsonElement ReadAndWrite<T>(JsonElement spec)
        where T : class => DeclarationJson.Write(DeclarationJson.Read<T>(spec));

    [Fact]
    public void Resume_revalidates_typed_specs_without_reapplying_external_text_limits()
    {
        var content = Valid.Replace("{b: second, a: first}", "{a: '" + new string('+', 200_000) + "'}");
        var accepted = Compiler().Compile([new ManifestFile("input.yaml", content)]);
        Assert.True(accepted.Valid);
        var declaration = Assert.Single(accepted.Declarations);
        Assert.True(Encoding.UTF8.GetByteCount(declaration.Spec.GetRawText()) > SnapshotSchema.MaximumContentBytes);
        var restored = Compiler()
            .Restore(
                SnapshotSchema.ApiVersion,
                [
                    new AcceptedManifestDeclaration(
                        declaration.Address.Kind,
                        declaration.Address.Name,
                        declaration.Spec.GetRawText()),
                ]);
        Assert.True(restored.Valid);
        Assert.Equal(declaration.Hash, Assert.Single(restored.Declarations).Hash);
        Assert.False(Compiler().Restore("gitops.vpole.cloud/v999", []).Valid);
        Assert.False(
            Compiler()
                .Restore(SnapshotSchema.ApiVersion, [new AcceptedManifestDeclaration("Unknown", "demo", "{}")])
                .Valid);
    }

    [Theory]
    // The API group before the project moved to its own domain.
    [InlineData("pole.io/v1alpha1")]
    [InlineData("gitops.vpole.cloud/v2")]
    [InlineData("")]
    public void Another_api_version_is_named_as_the_reason(string apiVersion)
    {
        var result = Compiler()
            .Compile([new ManifestFile("old.yaml", Valid.Replace(SnapshotSchema.ApiVersion, apiVersion))]);

        Assert.Equal(
            new DeclarationDiagnostic("old.yaml", 1, "apiVersion", "UnsupportedApiVersion"),
            Assert.Single(result.Diagnostics));
        Assert.Empty(result.Declarations);
    }

    [Fact]
    public void External_input_and_persisted_spec_limits_remain_bounded()
    {
        var overInput = Compiler()
            .Compile([new ManifestFile("input.yaml", new string('a', SnapshotSchema.MaximumContentBytes + 1))]);
        Assert.Contains(overInput.Diagnostics, item => item.Code == "SnapshotLimitExceeded");
        var overStored = Compiler()
            .Restore(
                SnapshotSchema.ApiVersion,
                [
                    new AcceptedManifestDeclaration(
                        "Widget",
                        "demo",
                        new string('a', SnapshotSchema.MaximumStoredSpecBytes + 1)),
                ]);
        Assert.False(overStored.Valid);
    }

    [Theory]
    [InlineData("apiVersion: gitops.vpole.cloud/v1alpha1", "apiVersion: gitops.vpole.cloud/v2")]
    [InlineData("kind: Widget", "kind: Unknown")]
    [InlineData("name: demo", "name: Demo")]
    [InlineData("name: demo", "name: demo-")]
    [InlineData("metadata:", "tenant: another\nmetadata:")]
    [InlineData("values: {b: second, a: first}", "values: {b: second, a: first}\n  unknown: true")]
    [InlineData("values: {b: second, a: first}", "values: &data {b: second, a: first}")]
    [InlineData("values: {b: second, a: first}", "values: {a: first, a: second}")]
    public void Whole_snapshot_rejects_unknown_fields_versions_kinds_names_aliases_and_duplicate_mapping_keys(
        string from,
        string to)
    {
        var result = Compiler()
            .Compile(
                [new ManifestFile("valid.yaml", Valid), new ManifestFile("invalid.yaml", Valid.Replace(from, to))]);
        Assert.False(result.Valid);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.File == "invalid.yaml");
    }

    [Theory]
    [InlineData("{shape: {radius: 1}}", """{"shape":{"radius":1}}""")]
    [InlineData("{shape: {}}", """{"shape":{}}""")]
    [InlineData("{shape: {type: Unknown, radius: 1}}", """{"shape":{"type":"Unknown","radius":1}}""")]
    public void Missing_or_unknown_type_discriminator_is_an_invalid_schema(string yaml, string json)
    {
        var compiler = Compiler(ReadAndWrite<ShapeSpec>);

        var compiled = compiler.Compile([new ManifestFile("shape.yaml", Manifest(yaml))]);
        var restored = compiler.Restore(
            SnapshotSchema.ApiVersion,
            [new AcceptedManifestDeclaration("Widget", "demo", json)]);

        Assert.Equal(
            new DeclarationDiagnostic("shape.yaml", 1, "spec", "InvalidSchema"),
            Assert.Single(compiled.Diagnostics));
        Assert.Equal(
            new DeclarationDiagnostic("Widget/demo.json", 1, "spec", "InvalidSchema"),
            Assert.Single(restored.Diagnostics));
    }

    [Fact]
    public void Polymorphic_spec_is_written_with_its_discriminator()
    {
        var compiled = Compiler(ReadAndWrite<ShapeSpec>)
            .Compile([new ManifestFile("shape.yaml", Manifest("{shape: {type: Circle, radius: 1}}"))]);

        Assert.True(compiled.Valid);
        Assert.Equal(
            """{"shape":{"radius":1,"type":"Circle"}}""",
            Assert.Single(compiled.Declarations).Spec.GetRawText());
    }

    [Fact]
    public void Unsupported_operations_of_a_provider_are_not_manifest_errors()
    {
        var throwing = Compiler(_ => throw new NotSupportedException("A defect of the provider."));
        Assert.Throws<NotSupportedException>(() => throwing.Compile([new ManifestFile("one.yaml", Valid)]));
        Assert.Throws<NotSupportedException>(() => throwing.Restore(
            SnapshotSchema.ApiVersion,
            [new AcceptedManifestDeclaration("Widget", "demo", "{}")]));

        // An abstract type that declares no discriminator is a programming error, not a wrong manifest.
        var undeclared = Compiler(ReadAndWrite<UndeclaredShapeSpec>);
        Assert.Throws<NotSupportedException>(() =>
            undeclared.Compile([new ManifestFile("shape.yaml", Manifest("{shape: {radius: 1}}"))]));
    }

    [Fact]
    public void Self_referencing_mapping_key_is_rejected_without_stopping_the_process()
    {
        var result = Compiler().Compile([new ManifestFile("recursive.yaml", "? &key [*key]\n: value\n")]);
        Assert.False(result.Valid);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.File == "recursive.yaml");
    }

    [Fact]
    public void Unordered_files_and_mapping_entries_have_the_same_normalized_hash()
    {
        var compiler = Compiler();
        var first = compiler.Compile([new ManifestFile("one.yaml", Valid)]);
        var second = compiler.Compile(
            [new ManifestFile("two.yaml", Valid.Replace("{b: second, a: first}", "{a: first, b: second}"))]);
        Assert.True(first.Valid);
        Assert.True(second.Valid);
        Assert.Equal(first.Declarations.Single().Hash, second.Declarations.Single().Hash);
    }

    [Fact]
    public void Duplicate_identity_across_documents_and_unsafe_paths_are_rejected()
    {
        Assert.Contains(
            Compiler().Compile([new ManifestFile("two.yaml", Valid + "\n---\n" + Valid)]).Diagnostics,
            item => item.Code == "DuplicateIdentity");
        Assert.Contains(
            Compiler().Compile([new ManifestFile("../unsafe.yaml", Valid)]).Diagnostics,
            item => item.Code == "UnsafePath");
    }

    [Fact]
    public void Provider_contribution_needs_no_engine_switch_and_duplicate_registration_fails()
    {
        Assert.Single(Compiler().Compile([new ManifestFile("one.yaml", Valid)]).Declarations);
        Assert.Throws<ArgumentException>(() => new DeclarativeProviderRegistry(
        [
            new TestProvider(),
            new TestProvider(),
        ]));
    }

    [Fact]
    public void Cyclic_operation_graph_is_rejected()
    {
        var one = new CompiledDeclaration(
            new ResourceAddress("Widget", "one"),
            JsonSerializer.SerializeToElement(new { }),
            "hash",
            [
                new DeclarationStep(
                    DeclarationPhase.Prepare,
                    [new DeclarationDependency(new ResourceAddress("Widget", "two"), DeclarationPhase.Prepare)]),
            ],
            "one",
            1);
        var two = one with
        {
            Address = new ResourceAddress("Widget", "two"),
            Steps =
            [
                new DeclarationStep(
                    DeclarationPhase.Prepare,
                    [new DeclarationDependency(new ResourceAddress("Widget", "one"), DeclarationPhase.Prepare)]),
            ],
        };
        Assert.False(DeclarationPlan.TryOrder([one, two], out _));
    }

    [Fact]
    public void Provider_owned_failure_types_need_no_platform_error_enum_or_string_control_flow()
    {
        IDeclarationFailure reason = new WidgetRejected(WidgetRejection.DependencyMissing);
        var result = new GitOperationResult("resource", reason);
        Assert.False(result.Applied);
        Assert.Same(reason, result.Failure);
        Assert.Equal("WidgetDependencyMissing", DeclarationFailureDiagnostics.Code(result.Failure, new TestProvider()));
        Assert.Equal("StaleExecution", DeclarationFailureDiagnostics.Code(new StaleGitExecution(), new TestProvider()));
        Assert.Equal(
            "OwnershipConflict",
            DeclarationFailureDiagnostics.Code(new GitDeclarationOwnershipConflict(), new TestProvider()));
        Assert.Null(DeclarationFailureDiagnostics.Code(null, new TestProvider()));
    }

    [Fact]
    public void Common_diagnostics_need_no_provider_and_unknown_owner_errors_still_require_owner_mapping()
    {
        Assert.Equal(
            nameof(GitLifecycleDependencyRetained),
            DeclarationFailureDiagnostics.CommonCode(new GitLifecycleDependencyRetained()));
        Assert.Equal(
            nameof(GitLifecycleDependencyRetained),
            DeclarationFailureDiagnostics.Code(new GitLifecycleDependencyRetained(), new TestProvider()));
        Assert.Equal("StaleExecution", DeclarationFailureDiagnostics.CommonCode(new StaleGitExecution()));
        Assert.Equal(
            "OwnershipConflict",
            DeclarationFailureDiagnostics.CommonCode(new GitDeclarationOwnershipConflict()));
        Assert.Null(DeclarationFailureDiagnostics.CommonCode(null));
        Assert.Null(DeclarationFailureDiagnostics.CommonCode(new WidgetRejected(WidgetRejection.DependencyMissing)));
        Assert.Throws<ArgumentException>(() =>
            DeclarationFailureDiagnostics.Code(new UnknownOwnerFailure(), new TestProvider()));
    }

    private sealed record UnknownOwnerFailure : IDeclarationFailure;

    private enum WidgetRejection { DependencyMissing }

    private sealed record WidgetRejected(
        WidgetRejection Reason
    ) : IDeclarationFailure;

    private sealed record TestSpec(
        Dictionary<string, string> Values
    );

    private sealed record ShapeSpec(
        Shape Shape
    );

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(Circle), nameof(Circle))]
    private closed record Shape;

    private sealed record Circle(
        int Radius
    ) : Shape;

    private sealed record UndeclaredShapeSpec(
        UndeclaredShape Shape
    );

    private abstract record UndeclaredShape;

    private sealed class TestProvider(
        Func<JsonElement, JsonElement>? normalize = null
    ) : IDeclarativeResourceProvider
    {
        public string Kind => "Widget";

        public string DescribeFailure(IDeclarationFailure failure) => failure switch
        {
            WidgetRejected { Reason: WidgetRejection.DependencyMissing } => "WidgetDependencyMissing",
            _ => throw new ArgumentException("Unknown widget failure.", nameof(failure)),
        };

        public JsonElement NormalizeAndValidate(JsonElement spec) => (normalize ?? ReadAndWrite<TestSpec>)(spec);

        public IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec) =>
            [new(DeclarationPhase.Prepare, [])];

        public Task<string?> ResolveAsync(
            ResolveDeclaredResourceRequest request,
            IClientSessionHandle session,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
