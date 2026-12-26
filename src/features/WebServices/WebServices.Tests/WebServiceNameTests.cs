// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceNameTests
{
    private static readonly WebService Valid = WebServiceNativeObservationTests.Resource;

    private static readonly ResourceDeploymentObservationContext Context = WebServiceNativeObservationTests.Context;

    [Theory]
    [InlineData("a")]
    [InlineData("api")]
    [InlineData("orders-api-2")]
    [InlineData("orders--api")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Domain_accepts_a_technical_name(string name) => Assert.Equal(name, Create(name).Name);

    [Theory]
    [InlineData("")]
    [InlineData("My App")]
    [InlineData("Api")]
    [InlineData("api_v1")]
    [InlineData("api.v1")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("-api")]
    [InlineData("api-")]
    [InlineData("1api")]
    [InlineData(" api")]
    [InlineData("api\n")]
    [InlineData("ap\u0456")] // A Cyrillic letter that looks like "i".
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Domain_refuses_every_other_name(string name) => Assert.Throws<ArgumentException>(() => Create(name));

    [Theory]
    [InlineData("")]
    [InlineData("My App")]
    [InlineData("Api")]
    [InlineData("api_v1")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("api\n")]
    [InlineData("api\n.v1")]
    public void Object_names_are_not_built_from_a_name_that_Kubernetes_refuses(string name) => Assert.All(
        new Func<string, string>[]
        {
            WebServiceInKubernetes.BuildDeploymentName,
            WebServiceInKubernetes.BuildConfigMapName,
            WebServiceInKubernetes.BuildServiceName,
            WebServiceInKubernetes.BuildIngressName,
            WebServiceInKubernetes.BuildTlsSecretName,
            WebServiceInKubernetes.BuildAutoscalerName,
        },
        build => Assert.Throws<ArgumentException>(() => build(name)));

    [Theory]
    [InlineData("My App")]
    [InlineData("a/b")]
    public async Task Observation_of_a_service_whose_name_Kubernetes_refuses_is_unavailable_without_a_request(
        string name)
    {
        var api = new FakeKubernetesApi().AddNamespace("owned");
        using var client = api.CreateClient();
        var observer = new WebServiceResourceDeploymentObserver(
            (
                _, _,
                _) => Task.FromResult<WebService?>(Valid with { Name = name }),
            new FixedKubernetesClientProvider(client));

        var observed = await observer.ObserveAsync(Context.Deployment);
        var bound = await observer.ObserveBoundAsync(Context, "controller");
        var diagnostics = await observer.DiscoverAsync(Context.Deployment);

        Assert.Equal("WebServiceNameInvalid", Assert.IsType<UnavailableWorkloadObservation>(observed).Reason);
        Assert.Equal("WebServiceNameInvalid", Assert.IsType<UnavailableWorkloadObservation>(bound.Observation).Reason);
        Assert.IsType<UnavailableWorkloadDiagnostics>(diagnostics);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("My App")]
    [InlineData("a/b")]
    public async Task Changes_of_a_service_whose_name_Kubernetes_refuses_are_unavailable_without_a_request(string name)
    {
        var api = new FakeKubernetesApi().AddNamespace("owned");
        using var client = api.CreateClient();
        var source = new WebServiceResourceDeploymentChangeSource(
            (
                _, _,
                _) => Task.FromResult<WebService?>(Valid with { Name = name }),
            new FixedKubernetesClientProvider(client),
            (_, _) => throw new InvalidOperationException("The target must not be read."),
            new UnusedReadBudget(),
            TimeProvider.System);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        List<ResourceDeploymentObservationChange> changes = [];

        await foreach (var change in source.WatchAsync(Context, cancellation.Token))
            changes.Add(change);

        Assert.Equal(ResourceDeploymentObservationChangeKind.Unavailable, Assert.Single(changes).Kind);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("My App")]
    [InlineData("a/b")]
    public async Task Secret_rollout_of_a_service_whose_name_Kubernetes_refuses_stays_pending(string name)
    {
        var observer = new WebServiceSecretRolloutObserver(
            (
                _, _,
                _) => Task.FromResult<WebService?>(Valid with { Name = name }),
            (_, _) => throw new InvalidOperationException("The deployments must not be read."),
            (_, _) => throw new InvalidOperationException("The placement must not be read."),
            new FixedKubernetesClientProvider(null!));

        var outcome = await observer.ObserveAsync(Valid.TenantId, Valid.Id, CancellationToken.None);

        Assert.IsType<SecretConsumerRolloutPending>(outcome.Value);
    }

    private static WebService Create(string name) => WebServiceFactory.Create(
        name,
        Valid.TenantId,
        Valid.ResourceGroupId,
        Valid.IsolationScopeId,
        Valid.Spec,
        Valid.Exposure,
        WebServiceFactory.DefaultOptions);

    private sealed class UnusedReadBudget : IObservationReadBudget
    {
        public Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct = default) =>
            throw new InvalidOperationException("Nothing must be read.");
    }
}
