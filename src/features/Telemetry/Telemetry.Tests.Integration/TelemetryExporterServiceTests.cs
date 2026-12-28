// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Consumers;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>The exporter as the server runs it, with its background service and the schedule in MongoDB.</summary>
[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryExporterServiceTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Collector = "vpole-telemetry";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly FakeKubernetesApi cluster = new FakeKubernetesApi(TimeProvider.System).AddNamespace(Collector);
    private volatile DeploymentTargetLookupDto? target;

    private IMongoCollection<TelemetryExporterSchedule> Schedules =>
        mongo.Database.GetCollection<TelemetryExporterSchedule>("TelemetryExporterSchedules");

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task The_server_starts_without_a_cluster_and_the_exporter_comes_with_one()
    {
        using var kubernetes = cluster.CreateClient();
        await using var host = await new TelemetryTestSetup(mongo).StartAsync(
            configure: services =>
            {
                services.RemoveAll<InspectTelemetryCollector>();
                services.RemoveAll<LookupDefaultDeploymentTarget>();
                services.RemoveAll<IKubernetesClientProvider>();
                services.AddSingleton<LookupDefaultDeploymentTarget>(_ => Task.FromResult(
                    target is { } connected
                        ? connected
                        : (LookupDefaultDeploymentTargetOutcome)new DefaultDeploymentTargetLookupError(
                            new DefaultDeploymentTargetNotConfigured())));
                services.AddSingleton<IKubernetesClientProvider>(new Clients(kubernetes));
                services.TryAddSingleton<GetRuntimeCellNamespacePrefix>(() => "feature-test");
                services.AddTelemetryRuntime(new ConfigurationBuilder().Build());
            });
        using var client = Client(host);
        client.DefaultRequestHeaders.Remove(TenantHeaders.TenantId);
        client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var waiting = await WaitAsync(schedule => schedule.LeaseExpiresAtUtc == DateTime.UnixEpoch);
        // The turn has succeeded: a failed one would be repeated after seconds, with a warning each time.
        Assert.Equal(DateTime.UnixEpoch, waiting.RetryAtUtc);
        Assert.True(waiting.ObserveAtUtc > DateTime.UtcNow.AddMinutes(4));
        Assert.Equal(["ClusterNotConfigured"], await ProblemsAsync());
        Assert.Empty(cluster.Requests);

        SeedChart();
        target = Connected();
        await using (var scope = host.Services.CreateAsyncScope())
            await ActivatorUtilities.CreateInstance<ScheduleExporterOnClusterChanged>(scope.ServiceProvider).Handle();
        await WaitAsync(schedule => schedule.LastRolloutAtUtc > DateTime.UnixEpoch);

        var options = new TelemetryExporterOptions();
        Assert.Equal(
            TelemetryExporterManifest.Replicas,
            cluster.Get<V1StatefulSet>(options.Namespace, TelemetryExporterManifest.Name)!.Spec.Replicas);
        Assert.Equal("ExporterNotReady", (await ProblemsAsync())[^1]);

        async Task<string[]> ProblemsAsync() =>
        [
            .. (await client.GetFromJsonAsync<JsonElement>("/api/v1/platform/telemetry/collector"))
            .GetProperty("problems")
            .EnumerateArray()
            .Select(problem => problem.GetString()!),
        ];
    }

    private void SeedChart()
    {
        var labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = "vpole-telemetry" };
        V1ObjectMeta Metadata(string name) => new() { Name = name, NamespaceProperty = Collector, Labels = labels };
        cluster.Seed(new V1DaemonSet { Metadata = Metadata("agent"), Spec = new V1DaemonSetSpec() });
        cluster.Seed(
            new V1Deployment
            {
                Metadata = Metadata("receiver"),
                Spec = new V1DeploymentSpec { Replicas = 2, Selector = new V1LabelSelector { MatchLabels = labels } },
            });
    }

    private async Task<TelemetryExporterSchedule> WaitAsync(Func<TelemetryExporterSchedule, bool> reached)
    {
        var started = Stopwatch.GetTimestamp();
        TelemetryExporterSchedule? schedule = null;
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            schedule = await Schedules.Find(_ => true).FirstOrDefaultAsync();
            if (schedule is not null && reached(schedule))
                return schedule;
            await Task.Delay(100);
        }

        throw new TimeoutException($"The schedule of the exporter did not change as expected: {schedule}");
    }

    private static DeploymentTargetLookupDto Connected() => new(
        ObjectId.GenerateNewId().ToString(),
        "Cluster",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    TelemetryExporterReconciler.CollectorSourceName,
                    new DeploymentTargetPodNetworkSourceDto(
                        Collector,
                        ImmutableDictionary<string, string>.Empty.Add("app", "agent")))),
            DeploymentTargetNetworkDestinationsDto.None),
        1,
        true,
        true,
        false,
        "Healthy",
        "cluster",
        DeploymentTargetNetworkPolicyDto.Unknown with { Readiness = NetworkPolicyReadiness.EnforcementAttested });

    private sealed class Clients(
        IKubernetes client
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(client);
    }
}
