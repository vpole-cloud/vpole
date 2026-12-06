// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
/// Tests fake the Kubernetes API with <c>FakeKubernetesApi</c>, whose behavior is checked against a real
/// cluster, instead of declaring their own HTTP handlers that answer Kubernetes client requests.
/// </summary>
public sealed class KubernetesTestFakeTests
{
    private const string FakeOwner = "tests/Pole.Testing.Kubernetes/";

    /// <summary>
    /// Hand-written handlers that predate the shared fake. Remove an entry when its tests move to
    /// <c>FakeKubernetesApi</c>; tests of transport behavior the fake cannot express, such as TLS or
    /// connection faults, may keep theirs.
    /// </summary>
    private static readonly IReadOnlySet<string> HandWrittenKubernetesFakes = new HashSet<string>(StringComparer.Ordinal)
    {
        "src/features/Functions/Functions.Tests/FunctionRevisionKubernetesManagerScaleFenceTests.cs",
        "src/features/Postgres/Postgres.Tests/PostgresApplyConcurrencyTests.cs",
        "src/features/Postgres/Postgres.Tests/PostgresBackupReconciliationTests.cs",
        "src/features/Postgres/Postgres.Tests/PostgresObservationTests.cs",
        "src/features/PrivateAccess/PrivateAccess.Tests/PrivateAccessGatewayResourcesTests.cs",
        "src/features/RedisServices/RedisServices.Tests/RedisResourceDeploymentAdapterTests.cs",
        "src/features/ResourceConnections/ResourceConnections.Tests/ResourceConnectionPolicyTargetTests.cs",
        "src/features/WebServices/WebServices.Tests/WebServiceAutoscalingObservationTests.cs",
        "src/features/WebServices/WebServices.Tests/WebServiceAutoscalingTests.cs",
        "src/features/WebServices/WebServices.Tests/WebServiceNativeChangeSourceTests.cs",
        "tests/Pole.Testing.Tests/OwnedTestNamespaceTests.cs",
        "tests/Pole.Tests.Integration/ComputeProfiles/ComputeProfileTargetMappingValidatorTests.cs",
        "tests/Pole.Tests.Integration/DeploymentTargets/DeploymentTargetBootstrapperTests.cs",
        "tests/Pole.Tests.Integration/DeploymentTargets/DeploymentTargetProbeTests.cs",
        "tests/Pole.Tests.Integration/DeploymentTargets/KubernetesClientProviderTests.cs",
        "tests/Pole.Tests.Integration/Observability/ObservationMetricsTests.cs",
        "tests/Pole.Tests.Integration/Postgres/PostgresNativeObservationTests.cs",
        "tests/Pole.Tests.Integration/RedisServices/RedisNativeObservationTests.cs",
        "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesNativeWatchTests.cs",
        "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesWorkloadDiagnosticsTests.cs",
        "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesWorkloadObservationTests.cs",
        "tests/Pole.Tests.Integration/ResourceDeployments/ResourceIngressPolicyTests.cs",
        "tests/Pole.Tests.Integration/ResourceGroups/RuntimeCellNamespaceTests.cs",
        "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationMetricsTests.cs",
        "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationOwnerTests.cs",
        "tests/Pole.Tests.Kubernetes/FunctionApps/FunctionSecretActivationKubernetesTests.cs",
    };

    [Fact]
    public void Tests_FakeTheKubernetesApiWithTheSharedFake()
    {
        var declaring = ArchitectureSources.RepositoryCSharp()
            .Where(source => IsTestSource(source.RelativePath) && !source.RelativePath.StartsWith(FakeOwner, StringComparison.Ordinal))
            .Where(source => UsesKubernetesClient(source.Root) && DeclaresHttpHandler(source.Root))
            .Select(source => source.RelativePath)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(declaring.Except(HandWrittenKubernetesFakes).Order(StringComparer.Ordinal));
        Assert.Empty(HandWrittenKubernetesFakes.Except(declaring).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("using k8s;\nclass Fake : DelegatingHandler { }", true)]
    [InlineData("using k8s.Models;\nclass Fake : System.Net.Http.HttpMessageHandler { }", true)]
    [InlineData("using System.Net.Http;\nclass Fake : DelegatingHandler { }", false)]
    [InlineData("using k8s;\nclass Fake : IDisposable { }", false)]
    public void Detection_RequiresAKubernetesClientAndAnHttpHandler(string code, bool expected)
    {
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code).GetRoot();

        Assert.Equal(expected, UsesKubernetesClient(root) && DeclaresHttpHandler(root));
    }

    private static bool IsTestSource(string path) => path.Split('/')[..^1].Any(segment =>
        segment.StartsWith("Pole.Tests", StringComparison.Ordinal) ||
        segment.StartsWith("Pole.Testing", StringComparison.Ordinal) ||
        segment.EndsWith(".Tests", StringComparison.Ordinal) ||
        segment.Contains(".Tests.", StringComparison.Ordinal));

    private static bool UsesKubernetesClient(Microsoft.CodeAnalysis.SyntaxNode root) => root.DescendantNodes()
        .OfType<UsingDirectiveSyntax>()
        .Any(directive => directive.Name?.ToString() is { } name &&
            (name == "k8s" || name.StartsWith("k8s.", StringComparison.Ordinal)));

    private static bool DeclaresHttpHandler(Microsoft.CodeAnalysis.SyntaxNode root) => root.DescendantNodes()
        .OfType<ClassDeclarationSyntax>()
        .SelectMany(type => type.BaseList?.Types ?? [])
        .Any(baseType => baseType.Type.ToString().Split('.')[^1] is "DelegatingHandler" or "HttpMessageHandler");
}
