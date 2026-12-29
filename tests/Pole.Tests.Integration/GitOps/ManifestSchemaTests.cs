// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Testing;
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
    private const string Examples = "src/features/GitOps/examples";

    private ManifestCompiler Compiler => Services.GetRequiredService<ManifestCompiler>();

    [Theory]
    [InlineData("type: http", "type: Nope")]
    [InlineData(", type: http", "")]
    [InlineData("{route: hello, methods: [GET], exposure: Internal, type: http}", "{}")]
    [InlineData("type: timer\n", "\n")]
    public void Function_trigger_with_an_unknown_or_missing_type_is_an_invalid_schema(string from, string to)
    {
        var files = FunctionSnapshot();
        files[1] = files[1] with { Content = Replace(files[1].Content, from, to) };

        Assert.Equal(
            new DeclarationDiagnostic("function.yaml", 1, "spec", "InvalidSchema"),
            Assert.Single(Compiler.Compile(files).Diagnostics));
    }

    [Fact]
    public void Stored_function_trigger_without_a_type_is_an_invalid_schema()
    {
        var spec = JsonNode.Parse(Function().Spec.GetRawText())!;
        spec["handlers"]![0]!["trigger"]!.AsObject().Remove("type");

        Assert.Equal(
            new DeclarationDiagnostic("FunctionApp/function-worker.json", 1, "spec", "InvalidSchema"),
            Assert.Single(Restore("FunctionApp", "function-worker", spec).Diagnostics));
    }

    /// <summary>Accepted specs are stored and compared by hash, so reading rules must not change how they are written.</summary>
    [Fact]
    public void Function_triggers_keep_their_normalized_spec_and_hash()
    {
        var function = Function();

        Assert.Equal(
            """
                {"environment":{"APP_MODE":"production"},
                "functionRoute":"function-worker-demo",
                "handlers":[
                {"maxConcurrencyPerInstance":1,"name":"clock",
                "trigger":{"concurrencyPolicy":"Forbid","cron":"*/5 * * * *",
                "misfirePolicy":"Skip","retry":{"backoffSeconds":[5],"maxAttempts":2},"type":"timer"}},
                {"maxConcurrencyPerInstance":10,"name":"hello",
                "trigger":{"exposure":"Internal","methods":["GET"],"route":"hello","type":"http"}}],
                "image":{"name":"function","server":"example.test","tag":"one"},
                "internetAccess":false,
                "placement":{"computeProfile":"small","isolationScope":"function-scope"},
                "resourceGroup":"function-group",
                "resources":{"limits":{"cpuMillis":500,"memoryMi":512},"requests":{"cpuMillis":100,"memoryMi":256}},
                "scaling":{"activationTimeoutSeconds":120,"maxConcurrencyPerInstance":10,
                "maxInstances":2,"minInstances":0,"scaleDownDelaySeconds":60,"targetConcurrencyPerInstance":1},
                "secretEnvironment":{},
                "tags":["functions"]}
                """.ReplaceLineEndings(""),
            function.Spec.GetRawText());
        Assert.Equal("D4C80B1049486E17DFE1E1C4CF52F99726DDA28EC1B6A21530395D726D2712F9", function.Hash);
    }

    [Theory]
    [InlineData("resource-connection.yaml", "source", "spec.source")]
    [InlineData("resource-connection.yaml", "destination", "spec.destination")]
    [InlineData("secret-binding-web.yaml", "consumer", "spec")]
    public void Reference_without_a_kind_is_reported_at_its_field(
        string example,
        string reference,
        string field)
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

    /// <summary>The diagnostic is all that the author of a manifest sees, so it must have the field and the limit.</summary>
    [Theory]
    [InlineData("full", "secret.yaml", 30)]
    [InlineData("full", "secret-binding-web.yaml", 30)]
    [InlineData("backups", "destination.yaml", 30)]
    [InlineData("backups", "policy.yaml", 30)]
    [InlineData("full", "postgres-cluster.yaml", 30)]
    [InlineData("full", "function-app.yaml", 30)]
    public void Name_longer_than_its_kind_allows_is_refused_with_the_limit(
        string directory,
        string example,
        int limit)
    {
        var file = ReadExample(directory).Single(item => item.Path == $"manifests/{example}");
        var declaration = Assert.Single(Compiler.Compile([file]).Declarations);
        var spec = JsonNode.Parse(declaration.Spec.GetRawText())!;

        Assert.True(Compile(declaration.Address.Kind, new string('a', limit), spec).Valid);
        // 64 characters are too many for every kind.
        foreach (var length in new[] { limit + 1, 64 })
        foreach (var snapshot in new[]
                 {
                     Compile(declaration.Address.Kind, new string('a', length), spec),
                     Restore(declaration.Address.Kind, new string('a', length), spec),
                 })
        {
            var diagnostic = Assert.Single(snapshot.Diagnostics);
            Assert.Equal(($"NameLongerThan{limit}", "metadata.name"), (diagnostic.Code, diagnostic.Field));
        }
    }

    /// <summary>Provider credentials have generated names of up to 45 characters, and a manifest may bind them.</summary>
    [Fact]
    public void Binding_may_refer_to_a_Secret_with_a_longer_name()
    {
        var file = ReadExample("full").Single(item => item.Path == "manifests/secret-binding-web.yaml");
        var declaration = Assert.Single(Compiler.Compile([file]).Declarations);
        var spec = JsonNode.Parse(declaration.Spec.GetRawText())!;
        spec["secret"] = new string('a', 45);

        Assert.True(Compile(declaration.Address.Kind, declaration.Address.Name, spec).Valid);
    }

    /// <summary>
    /// Damages every value of every example, so a new kind or field is covered as soon as an example contains it.
    /// </summary>
    [Fact]
    public void Every_damaged_manifest_is_reported_without_an_exception()
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var file in RepositoryExampleFiles.Read(Examples, ""))
        foreach (var declaration in Compiler.Compile([new ManifestFile(file.Path, file.Content)]).Declarations)
        {
            var (kind, name) = declaration.Address;
            var original = declaration.Spec.GetRawText();
            Assert.True(Compile(kind, name, JsonNode.Parse(original)!).Valid, $"{file.Path}: {kind}");
            kinds.Add(kind);

            foreach (var path in Paths(JsonNode.Parse(original)!, []))
            foreach (var change in new[] { "removed", "{}", "null" })
            {
                var spec = JsonNode.Parse(original)!;
                Damage(spec, path, change);
                foreach (var (operation, run) in new (string, Func<string, string, JsonNode, CompiledSnapshot>)[]
                         {
                             (nameof(Compile), Compile), (nameof(Restore), Restore),
                         })
                    if (Record.Exception(() => run(kind, name, spec)) is { } exception)
                        failures.Add(
                            $"{operation} {kind} spec.{string.Join('.', path)} = {change} ({file.Path}): " +
                            $"{exception.GetType().Name}: {exception.Message}");
            }
        }

        Assert.True(
            failures.Count == 0,
            "These changes leave the compiler as an exception instead of a diagnostic:" +
            $"{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        var missing = Services.GetServices<IDeclarativeResourceProvider>()
            .Select(provider => provider.Kind)
            .Except(kinds)
            .ToArray();
        Assert.True(
            missing.Length == 0,
            $"No example covers {string.Join(", ", missing)}. Add a valid manifest of each kind below {Examples}.");
    }

    private CompiledDeclaration Function()
    {
        var files = FunctionSnapshot()
            .Select(file => file with
            {
                Content = file.Content.Replace(Data.TenantId, "demo", StringComparison.Ordinal)
            })
            .ToArray();
        return Compiler.Compile(files).Declarations.Single(item => item.Address.Kind == "FunctionApp");
    }

    private CompiledSnapshot Compile(
        string kind,
        string name,
        JsonNode spec) => Compiler.Compile(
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

    private CompiledSnapshot Restore(
        string kind,
        string name,
        JsonNode spec) => Compiler.Restore(
        ManifestCompiler.ApiVersion,
        [new AcceptedManifestDeclaration(kind, name, spec.ToJsonString())]);

    private static string Replace(
        string content,
        string from,
        string to)
    {
        Assert.Contains(from, content, StringComparison.Ordinal);
        return content.Replace(from, to, StringComparison.Ordinal);
    }

    private static IEnumerable<string[]> Paths(JsonNode? node, string[] path)
    {
        var children = node switch
        {
            JsonObject value => value.Select(item => (item.Key, item.Value)),
            JsonArray value => value.Select((item, index) => (index.ToString(CultureInfo.InvariantCulture), item)),
            _ => [],
        };
        foreach (var (key, child) in children)
        {
            string[] childPath = [.. path, key];
            yield return childPath;
            foreach (var nested in Paths(child, childPath))
                yield return nested;
        }
    }

    private static void Damage(
        JsonNode spec,
        string[] path,
        string change)
    {
        var parent = path[..^1]
            .Aggregate(spec, (node, key) => node is JsonArray array ? array[Index(key)]! : node[key]!);
        var removed = change == "removed";
        var value = removed ? null : JsonNode.Parse(change);
        switch (parent)
        {
            case JsonArray array when removed:
                array.RemoveAt(Index(path[^1]));
                break;
            case JsonArray array:
                array[Index(path[^1])] = value;
                break;
            case JsonObject properties when removed:
                properties.Remove(path[^1]);
                break;
            default:
                parent[path[^1]] = value;
                break;
        }

        static int Index(string key) => int.Parse(key, CultureInfo.InvariantCulture);
    }
}
