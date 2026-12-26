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
    private const string FakeOwner = "tests/Pole.Testing.Kubernetes/FakeKubernetes";

    /// <summary>Shared hand-written watch fakes that predate <c>FakeKubernetesApi</c>.</summary>
    private static readonly string[] LegacyWatchFakes = ["NativeWatchTestHandler", "NativeWatchTestClient"];

    /// <summary>
    /// Sources that predate the shared fake and declare, wire or use a hand-written Kubernetes HTTP
    /// handler. Remove an entry when its tests move to <c>FakeKubernetesApi</c>; tests of transport
    /// behavior the fake cannot express, such as TLS or connection faults, may keep theirs.
    /// </summary>
    private static readonly IReadOnlySet<string> HandWrittenKubernetesFakes
        = new HashSet<string>(StringComparer.Ordinal)
        {
            "src/features/Functions/Functions.Tests/FunctionRevisionKubernetesManagerScaleFenceTests.cs",
            "src/features/Postgres/Postgres.Tests/PostgresApplyConcurrencyTests.cs",
            "src/features/Postgres/Postgres.Tests/PostgresBackupReconciliationTests.cs",
            "src/features/Postgres/Postgres.Tests/PostgresObservationTests.cs",
            "src/features/PrivateAccess/PrivateAccess.Tests/PrivateAccessGatewayResourcesTests.cs",
            "src/features/RedisServices/RedisServices.Tests/RedisResourceDeploymentAdapterTests.cs",
            "src/features/WebServices/WebServices.Tests/WebServiceAutoscalingObservationTests.cs",
            "src/features/WebServices/WebServices.Tests/WebServiceAutoscalingTests.cs",
            "src/features/WebServices/WebServices.Tests/WebServiceNativeChangeSourceTests.cs",
            "src/features/WebServices/WebServices.Tests/WebServiceNativeObservationTests.cs",
            "tests/Pole.Testing.Kubernetes/NativeWatchTestClient.cs",
            "tests/Pole.Testing.Kubernetes/NativeWatchTestHandler.cs",
            "tests/Pole.Tests.Integration/ComputeProfiles/ComputeProfileTargetMappingValidatorTests.cs",
            "tests/Pole.Tests.Integration/DeploymentTargets/DeploymentTargetBootstrapperTests.cs",
            "tests/Pole.Tests.Integration/DeploymentTargets/DeploymentTargetProbeTests.cs",
            "tests/Pole.Tests.Integration/DeploymentTargets/KubernetesClientProviderTests.cs",
            "tests/Pole.Tests.Integration/Observability/ObservationMetricsTests.cs",
            "tests/Pole.Tests.Integration/Postgres/PostgresBackupHistoryTests.cs",
            "tests/Pole.Tests.Integration/Postgres/PostgresCustomResourceWatchTests.cs",
            "tests/Pole.Tests.Integration/Postgres/PostgresNativeObservationTests.cs",
            "tests/Pole.Tests.Integration/RedisServices/RedisNativeObservationTests.cs",
            "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesNativeWatchTests.cs",
            "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesWorkloadDiagnosticsTests.cs",
            "tests/Pole.Tests.Integration/ResourceDeployments/KubernetesWorkloadObservationTests.cs",
            "tests/Pole.Tests.Integration/ResourceDeployments/ResourceIngressPolicyTests.cs",
            "tests/Pole.Tests.Integration/ResourceGroups/RuntimeCellNamespaceTests.cs",
            "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationApiTests.cs",
            "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationMetricsTests.cs",
            "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationNativeTests.cs",
            "tests/Pole.Tests.Integration/StorageProfiles/StorageObservationOwnerTests.cs",
            "tests/Pole.Tests.Kubernetes/FunctionApps/FunctionSecretActivationKubernetesTests.cs",
        };

    [Fact]
    public void Tests_FakeTheKubernetesApiWithTheSharedFake()
    {
        var declaring = ArchitectureSources.RepositoryCSharp()
            .Where(source => IsTestSource(source.RelativePath) &&
                !source.RelativePath.StartsWith(FakeOwner, StringComparison.Ordinal))
            .Where(source => FakesKubernetesByHand(source.Root))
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

        Assert.Equal(expected, FakesKubernetesByHand(root));
    }

    [Theory]
    [InlineData("class T { k8s.Kubernetes C(Api api) => new(new KubernetesClientConfiguration(), api); }", true)]
    [InlineData("class T { object C(object config, Api api) => new k8s.Kubernetes(config, api); }", true)]
    [InlineData("class T { object C() => new Kubernetes(new KubernetesClientConfiguration()); }", false)]
    [InlineData("class T { object C() => NativeWatchTestClient.Create(new NativeWatchTestHandler()); }", true)]
    public void Detection_FindsAHandlerWiredIntoAClientOrALegacyWatchFake(string code, bool expected)
    {
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code).GetRoot();

        Assert.Equal(expected, FakesKubernetesByHand(root));
    }

    private static bool FakesKubernetesByHand(Microsoft.CodeAnalysis.SyntaxNode root) =>
        (UsesKubernetesClient(root) && DeclaresHttpHandler(root)) || WiresHandlerIntoClient(root) || root
            .DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Any(name => LegacyWatchFakes.Contains(name.Identifier.Text));

    /// <summary>
    /// Finds a client built with extra arguments, which are HTTP handlers, wherever the handler is declared.
    /// </summary>
    private static bool WiresHandlerIntoClient(Microsoft.CodeAnalysis.SyntaxNode root) => root.DescendantNodes()
        .OfType<BaseObjectCreationExpressionSyntax>()
        .Any(creation => creation.ArgumentList is { Arguments.Count: > 1 } arguments &&
            ((creation is ObjectCreationExpressionSyntax explicitType &&
                explicitType.Type.ToString().Split('.')[^1] == "Kubernetes") || arguments.Arguments.Any(argument =>
                argument.Expression is ObjectCreationExpressionSyntax configuration &&
                configuration.Type.ToString().Split('.')[^1] == "KubernetesClientConfiguration")));

    private static bool IsTestSource(string path) => path.Split('/')[..^1]
        .Any(segment => segment.StartsWith("Pole.Tests", StringComparison.Ordinal) ||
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
