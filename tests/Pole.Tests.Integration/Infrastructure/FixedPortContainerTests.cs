// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using MongoDB.Bson;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Real runtime failures. FixedPortContainerPolicyTests covers the rules without a runtime.</summary>
public sealed class FixedPortContainerTests : IDisposable
{
    private readonly string _evidence = Directory.CreateTempSubdirectory("pole-fixed-port-").FullName;

    public void Dispose() => Directory.Delete(_evidence, recursive: true);

    [Fact]
    public async Task MongoStartsOnAnotherPortWhenTheChosenPortIsTaken()
    {
        using var holder = Listen();
        var fixture = new PortTakenOnceFixture(holder, _evidence);
        try
        {
            await fixture.InitializeAsync();

            Assert.Equal(2, fixture.Created.Count);
            await AssertRemovedAsync(fixture.Created[0]);
            await fixture.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
            Assert.DoesNotContain($":{Port(holder)}/", fixture.ConnectionString, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReportsTheOriginalErrorWhenEveryChosenPortIsTaken()
    {
        using var holder = Listen();
        var created = new List<string>();

        await Assert.ThrowsAsync<DockerApiException>(() => FixedPortContainer.StartAsync(
            port => Track(created, Redis(port).Build()),
            () => Port(holder),
            _evidence));

        Assert.Equal(FixedPortContainer.MaximumAttempts, created.Count);
        foreach (var containerId in created)
            await AssertRemovedAsync(containerId);
    }

    [Fact]
    public async Task DoesNotRetryAContainerThatExits()
    {
        var created = new List<string>();

        await Assert.ThrowsAsync<ContainerNotRunningException>(() => FixedPortContainer.StartAsync(
            // A command that exits by itself can end before Testcontainers has seen the published port. Docker then
            // reports no port, and Testcontainers waits 15 seconds for it and throws a TimeoutException. "sleep" runs
            // until the startup callback, which comes after that check, and never opens the port of the wait strategy.
            port => Track(created, Redis(port).WithCommand("sleep", "infinity").WithStartupCallback(KillAsync).Build()),
            evidenceDirectory: _evidence));

        await AssertRemovedAsync(Assert.Single(created));
        Assert.Empty(Directory.GetFiles(_evidence));
    }

    private static ContainerBuilder Redis(int port) => new ContainerBuilder("redis:7.4-alpine")
        .WithTestOwnership(TestRunIdentity.Create())
        .WithPortBinding(port, 6379)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379));

    private static async Task KillAsync(IContainer container, CancellationToken cancellationToken)
    {
        using var client = TestcontainersSettings.OS
            .DockerEndpointAuthConfig
            .GetDockerClientBuilder(Guid.Empty)
            .Build();
        await client.Containers.KillContainerAsync(container.Id, new(), cancellationToken);
    }

    /// <summary>Asks the runtime, because the disposed container object no longer knows its ID.</summary>
    private static async Task AssertRemovedAsync(string containerId)
    {
        using var client = TestcontainersSettings.OS
            .DockerEndpointAuthConfig
            .GetDockerClientBuilder(Guid.Empty)
            .Build();
        await Assert.ThrowsAsync<DockerContainerNotFoundException>(() =>
            client.Containers.InspectContainerAsync(containerId));
    }

    private static IContainer Track(List<string> created, IContainer container)
    {
        container.Created += (_, _) => created.Add(container.Id);
        return container;
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private sealed class PortTakenOnceFixture(
        TcpListener holder,
        string evidence
    ) : Testing.MongoReplicaSetFixture
    {
        public List<string> Created { get; } = [];

        protected override Task<(IContainer Container, int Port)> StartContainerAsync(Func<int, IContainer> build)
        {
            var ports = new Queue<int>([Port(holder)]);
            return FixedPortContainer.StartAsync(
                port => Track(Created, build(port)),
                () => ports.TryDequeue(out var taken) ? taken : FreePort(),
                evidence);
        }

        private static int FreePort()
        {
            using var listener = Listen();
            return Port(listener);
        }
    }
}
