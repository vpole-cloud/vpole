// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Functions.Protocol;
using Pole.Testing;
using Pole.Tests.Kubernetes.Infrastructure;

namespace Pole.Tests.Kubernetes.FunctionApps;

internal static class FunctionKubernetesTestData
{
    /// <summary>The first revision of a function, placed in the namespace of the test.</summary>
    public static FunctionRevisionInKubernetes CreateSubject(
        string namespaceName,
        FunctionImage image,
        FunctionConfiguration configuration,
        int activationTimeoutSeconds)
    {
        var input = new FunctionRevisionSpecInput(
            image,
            PoleFunctionProtocol.Version,
            configuration,
            new FunctionResources(new FunctionResourceValues(100, 256), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(1, 1, 1, 10, 60, activationTimeoutSeconds),
            [
                new FunctionHandlerSpec(
                    "hello",
                    10,
                    new HttpFunctionTriggerSpec("", "hello", ["GET"], FunctionExposure.Internal)),
            ],
            InternetAccess: false);
        var created = FunctionAppFactory.Create(
            "tenant-live",
            "507f1f77bcf86cd799439043",
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439041",
                "507f1f77bcf86cd799439042",
                TestPlatformDefaults.DeploymentTargetId),
            "function-live",
            "function-live",
            input,
            [],
            DateTimeOffset.UtcNow);
        return new FunctionRevisionInKubernetes(
            created.FunctionApp,
            created.Revision,
            new FunctionResourcePlacement(
                created.FunctionApp.Placement.ResourceDeploymentId,
                created.FunctionApp.Placement.RuntimeCellId,
                TestPlatformDefaults.DeploymentTargetId,
                namespaceName,
                "507f1f77bcf86cd799439044",
                KubernetesComputeTestData.ContractCompute(TestPlatformDefaults.DeploymentTargetId)));
    }

    /// <summary>
    ///     The policies that every runtime cell has before its first workload. The pod of a function waits for them, so it
    ///     never starts without them.
    /// </summary>
    public static async Task CreateCellPoliciesAsync(
        IKubernetes kubernetes,
        FunctionRevisionInKubernetes subject,
        CancellationToken ct)
    {
        var cell = RuntimeCellFactory.Create(
            "507f1f77bcf86cd799439053",
            subject.App.ResourceGroupId,
            subject.Placement.IsolationScopeId,
            TestPlatformDefaults.DeploymentTargetId,
            subject.Namespace,
            RuntimeCellFactory.DefaultOptions);
        foreach (var policy in RuntimeCellNetworkPolicyManifestBuilder.Build(cell))
            await kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                policy,
                subject.Namespace,
                cancellationToken: ct);
    }
}
