// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using k8s;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Npgsql;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Kubernetes.Infrastructure;
using Pole.Features.Telemetry.Contracts;
using Xunit;
using PostgresCluster = Pole.Features.Postgres.Domain.PostgresCluster;

namespace Pole.Features.Postgres.Tests.Kubernetes;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "Postgres")]
public sealed class PostgresKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    [KubernetesFact("cnpg")]
    public async Task OperatorCreateAsync_WaitsForClusterReadiness_AndExecutesSimpleSql()
    {
        var cluster = BuildOperatorCluster();
        IPostgresClusterDeploymentManager manager = new PostgresClusterDeploymentManager(CreateSettings());
        using var projection = new ManagedProjectionFixture(Kubernetes, cluster, NamespaceName);
        await projection.ApplyAsync("initial-secret");

        await manager.ApplyAsync(
            Kubernetes,
            cluster,
            projection.Credentials,
            NamespaceName,
            Target.StorageClassName,
            Compute(),
            Metadata(),
            CancellationToken.None);
        await WaitForClusterReadyAsync(
            PostgresClusterKubernetesBuilder.buildResourceName(cluster.Id),
            expectedReadyInstances: cluster.Spec.Instances);

        var result = await ExecuteSimpleSqlAsync(cluster);

        Assert.Equal(1, result);
        // CloudNativePG names the container and always serves metrics, so Pole configures nothing for them.
        var sources = PostgresTelemetry.Resource.Sources;
        var endpoint = Assert.Single(Assert.IsType<FixedMetricsEndpoints>(sources.Metrics).Endpoints);
        var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(
            $"{PostgresClusterKubernetesBuilder.buildResourceName(cluster.Id)}-1",
            NamespaceName);
        var container = Assert.Single(pod.Spec.Containers, container => container.Name == endpoint.Container);
        Assert.Equal(
            endpoint.Port,
            Assert.Single(container.Ports, port => port.Name == endpoint.PortName).ContainerPort);
        Assert.Equal(container.Name, Assert.Single(Assert.IsType<NamedContainerLogs>(sources.Logs).Containers));
        var page = await ReadPodMetricsAsync(pod.Metadata.Name, endpoint.Port);
        Assert.Contains("\ncnpg_collector_up{", page, StringComparison.Ordinal);
        // The collector drops a scrape of more than 10,000 samples, so an empty cluster has to stay far below.
        var samples = page.Split('\n').Count(line => line.Length > 0 && line[0] != '#');
        new TestPhaseJournal("postgres-metrics-page").Record(TestPhase.Action, observationVersion: samples);
        Assert.InRange(samples, 1, 2_000);
    }

    private static PostgresCluster BuildOperatorCluster() => PostgresCluster.Create(
        PostgresTestData.TenantId,
        "postgres-k8s",
        ObjectId.GenerateNewId().ToString(),
        17,
        PostgresTestData.DefaultStorageProfileId,
        new CreatePostgresClusterOptions(
            FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
            1,
            5,
            PostgresReplicationMode.Asynchronous));

    private static PostgresResourceDeploymentMetadata Metadata() => new(
        "507f1f77bcf86cd799439044",
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        PostgresTestData.DefaultDeploymentTargetId,
        1);

    private static KubernetesComputeConfiguration Compute() => new(
        new KubernetesComputeResourceValues(250, 256),
        new KubernetesComputeResourceValues(1000, 1024),
        ComputeArchitecture.Any,
        [],
        [],
        [],
        [],
        [],
        null);

    private static PostgresSettings CreateSettings() => new()
    {
        OperatorImage = new PostgresImageSettings { Server = "ghcr.io", Name = "cloudnative-pg/postgresql" },
    };

    private async Task WaitForClusterReadyAsync(
        string clusterId,
        int expectedReadyInstances,
        int timeoutSeconds = 180)
    {
        var elapsed = Stopwatch.StartNew();
        string? lastStatus = null;

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            var clusterResource = await Kubernetes.CustomObjects.GetNamespacedCustomObjectAsync(
                group: "postgresql.cnpg.io",
                version: "v1",
                namespaceParameter: NamespaceName,
                plural: "clusters",
                name: clusterId);

            var document = JsonSerializer.SerializeToNode(clusterResource)!.AsObject();
            var status = document["status"]?.AsObject();
            lastStatus = status?.ToJsonString();

            var readyInstances = status?["readyInstances"]?.GetValue<int?>() ?? 0;
            if (readyInstances >= expectedReadyInstances)
                return;

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw await CreateTimeoutExceptionAsync(
            $"Postgres cluster '{clusterId}' did not become ready in namespace '{NamespaceName}'. " +
            $"Last status: {lastStatus ?? "<missing>"}");
    }

    private async Task<object?> ExecuteSimpleSqlAsync(PostgresCluster cluster, int timeoutSeconds = 60)
    {
        var elapsed = Stopwatch.StartNew();
        Exception? lastError = null;

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            try
            {
                await using var portForward = await KubernetesPortForwardSession.StartAsync(
                    Target,
                    NamespaceName,
                    $"service/{PostgresClusterKubernetesBuilder.buildReadWriteServiceName(cluster.Id)}",
                    remotePort: 5432);
                await using var connection = new NpgsqlConnection(
                    $"Host=127.0.0.1;Port={portForward.LocalPort};Database=postgres;Username=postgres;Password=initial-secret;SSL Mode=Disable;Timeout=5;Command Timeout=15");
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT 1", connection);
                return await command.ExecuteScalarAsync();
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException
                                                  or InvalidOperationException)
            {
                lastError = exception;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync(
            $"Postgres service for cluster '{cluster.Id}' did not accept SQL connections in namespace '{NamespaceName}'.",
            lastError);
    }
}
