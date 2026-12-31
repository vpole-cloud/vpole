// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Pole.Tests.Kubernetes.Infrastructure;
using Xunit;

namespace Pole.Tests.Kubernetes.FunctionApps;

[Trait("Layer", "Kubernetes")]
public sealed class FunctionStartProblemKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    // Long enough for the wait of the pod for its network rules and for a small image.
    private const int ActivationTimeoutSeconds = 60;

    /// <summary>Both starts run at the same time, because each one lasts until its deadline.</summary>
    [KubernetesFact("registry")]
    public async Task Failed_start_says_that_the_image_is_missing_or_that_the_container_stopped()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        // The registry of the lab answers that it has no such image.
        var missing = Subject(new FunctionImage(fixture.State.Registry.ClusterHost, "pole/missing", "1", null, null));
        // Its user is 1234 and its program is a shell, which ends at once without a terminal.
        var stopping = Subject(
            new FunctionImage(
                "registry.k8s.io",
                "e2e-test-images/nonroot",
                "1.4",
                "sha256:ee9f50b3c64b174d296d91ca9f69a914ac30e59095dfb462b2b518ad28a63655",
                null));
        await FunctionKubernetesTestData.CreateCellPoliciesAsync(Kubernetes, missing, ct);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var manager = new FunctionRevisionKubernetesManager(
            new FixedKubernetesClientProvider(Kubernetes),
            new TestDeploymentTargetLookup().LookupAsync,
            (_, _) => Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
            [],
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new NetworkPolicyWaitOptions()));

        var reasons = await Task.WhenAll(FailedStartAsync(missing), FailedStartAsync(stopping));

        Assert.Contains(reasons[0], new[] { "ErrImagePull", "ImagePullBackOff" });
        Assert.Contains(reasons[1], new[] { "CrashLoopBackOff", "Completed" });
        return;

        async Task<string?> FailedStartAsync(FunctionRevisionInKubernetes subject)
        {
            Assert.IsType<FunctionRevisionKubernetesMutationCompleted>((await manager.ApplyAsync(subject, ct)).Value);
            // Nothing fills the registry of endpoints: neither pod can become ready.
            var activator = new FunctionRevisionActivator(
                new FunctionEndpointRegistry(TimeProvider.System),
                new GrantingCoordinator(),
                manager,
                TimeProvider.System);
            var outcome = await activator.EnsureActiveAsync(subject, ct);
            var error = Assert.IsType<FunctionRevisionActivationError>(outcome.Value);
            return Assert.IsType<FunctionActivationTimedOut>(error.Value).Reason;
        }
    }

    private FunctionRevisionInKubernetes Subject(FunctionImage image) => FunctionKubernetesTestData.CreateSubject(
        NamespaceName,
        image,
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        ActivationTimeoutSeconds);

    private sealed class GrantingCoordinator : IFunctionActivationCoordinator
    {
        public Task<FunctionActivationBeginDecision> BeginActivationAsync(
            FunctionRevisionCoordinationKey key,
            FunctionActivationBeginRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(
            new FunctionActivationBeginDecision(
                FunctionActivationBeginDecisionKind.Granted,
                new FunctionActivationLease(
                    request.OperationId,
                    "activation-lease",
                    Generation: 1,
                    request.DesiredReplicas,
                    DateTimeOffset.MaxValue),
                FunctionActivationRejection.None,
                0));

        public Task<FunctionActivationCompleteDecision> CompleteActivationAsync(
            FunctionRevisionCoordinationKey key,
            FunctionActivationCompleteRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FunctionActivationCompleteDecision.Completed);
    }
}
