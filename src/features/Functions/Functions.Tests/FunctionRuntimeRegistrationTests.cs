// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Functions.Runtime;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionRuntimeRegistrationTests
{
    [Fact]
    public void AddFunctionRuntimeFeatureWithoutAgentAuthenticationDoesNotRegisterActivator()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        services.AddFunctionRuntimeFeature(configuration);

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IFunctionRevisionActivator));
    }

    [Fact]
    public void Registration_KeepsExistingProviderAndAddsFunctionAdapter()
    {
        var services = new ServiceCollection();
        var other = ResourceDeploymentAdapterDescriptor.Create<OtherAdapter>(
            ResourceTypeId.Create("pole/test-provider"),
            ResourcePlacementCapability.SingleTarget);
        services.AddSingleton(other);
        services.AddFunctionRuntimeFeature(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var descriptors = provider.GetServices<ResourceDeploymentAdapterDescriptor>().ToArray();
        Assert.Contains(other, descriptors);
        var function = Assert.Single(descriptors, item => item.ResourceType.Value == "pole/function-app");
        Assert.Equal(typeof(FunctionResourceDeploymentAdapter), function.AdapterType);
    }

    private sealed class OtherAdapter : IResourceDeploymentAdapter
    {
        public Task<ResourceDeploymentAdapterResult> ApplyAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ResourceDeploymentAdapterResult>(ResourceDeploymentAdapterResult.Succeeded.Create());

        public Task<ResourceDeploymentAdapterResult> DeleteAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ResourceDeploymentAdapterResult>(ResourceDeploymentAdapterResult.Succeeded.Create());
    }
}
