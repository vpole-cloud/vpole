// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Reflection;
using System.Text.Json;
using Docker.DotNet;
using DotNet.Testcontainers.Containers;
using Pole.Testing;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class FixedPortContainerPolicyTests : IDisposable
{
    private readonly string _evidence = Directory.CreateTempSubdirectory("pole-fixed-port-").FullName;

    public static TheoryData<string> PortTakenTexts =>
        new()
        {
            """{"cause":"rootlessport listen tcp :40001: bind: address already in use","response":500}""",
            """{"message":"driver failed programming external connectivity on endpoint name-canary (id): failed to bind host port 0.0.0.0:40001/tcp: address already in use"}""",
            """{"message":"driver failed programming external connectivity on endpoint name-canary (id): failed to bind host port [::]:40001/tcp: address already in use"}""",
            """{"message":"driver failed programming external connectivity on endpoint name-canary (id): failed to bind host port for 0.0.0.0:40001:172.17.0.3:6379/tcp: address already in use"}""",
            """{"message":"driver failed programming external connectivity on endpoint name-canary (id): failed to bind host port for [::]:40001:172.17.0.3:6379/tcp: address already in use"}""",
            """{"message":"driver failed programming external connectivity on endpoint name-canary (id): Bind for 0.0.0.0:40001 failed: port is already allocated"}""",
        };

    public static TheoryData<string> OtherTexts =>
        new()
        {
            """{"message":"connection refused"}""",
            """{"message":"address already in use"}""",
            """{"message":"failed to bind host port 0.0.0.0:40002/tcp: address already in use"}""",
            """{"message":"failed to bind host port for 0.0.0.0:40002:172.17.0.3:40001/tcp: address already in use"}""",
            """{"message":"failed to bind host port 0.0.0.0:40001/tcp: permission denied"}""",
        };

    public void Dispose() => Directory.Delete(_evidence, recursive: true);

    [Theory]
    [MemberData(nameof(PortTakenTexts))]
    public async Task TriesANewPortWhenTheRuntimeSaysThatThePortIsTaken(string response)
    {
        var containers = new Queue<FakeContainer>([Fails(response), new FakeContainer()]);
        var used = containers.ToArray();

        var (_, port) = await StartAsync(containers);

        Assert.Equal(40002, port);
        Assert.Equal([1, 0], used.Select(container => container.Disposals));
        Assert.Equal([("Started", null), ("ContainerPortTaken", 1), ("ContainerStarted", 2)], Records());
        var evidence = File.ReadAllText(Assert.Single(Directory.GetFiles(_evidence)));
        Assert.DoesNotContain("40001", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", evidence, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OtherTexts))]
    public async Task DoesNotRetryAnyOtherAnswer(string response)
    {
        var failed = Fails(response);

        await Assert.ThrowsAsync<DockerApiException>(() => StartAsync(new Queue<FakeContainer>([failed])));

        Assert.Equal(1, failed.Disposals);
        Assert.Empty(Directory.GetFiles(_evidence));
    }

    [Fact]
    public async Task StopsAfterTheLastAttemptWithTheOriginalError()
    {
        var containers = Enumerable.Range(40001, 3)
            .Select(port => Fails($"Bind for 0.0.0.0:{port} failed: port is already allocated"))
            .ToArray();

        var error = await Assert.ThrowsAsync<DockerApiException>(() =>
            StartAsync(new Queue<FakeContainer>([.. containers, new FakeContainer()])));

        Assert.Same(containers[^1].StartFailure, error);
        Assert.All(containers, container => Assert.Equal(1, container.Disposals));
        Assert.Equal(("Failed", 3), Records()[^1]);
    }

    [Fact]
    public async Task ReportsTheOriginalErrorAndStopsWhenTheFailedContainerCannotBeRemoved()
    {
        var failed = Fails("Bind for 0.0.0.0:40001 failed: port is already allocated");
        failed.DisposeFailure = new InvalidOperationException("removal failed");
        var containers = new Queue<FakeContainer>([failed, new FakeContainer()]);

        var error = await Assert.ThrowsAsync<DockerApiException>(() => StartAsync(containers));

        Assert.Same(failed.StartFailure, error);
        Assert.Single(containers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovesTheContainerOfACancelledStart(bool removalFails)
    {
        var cancelled = new FakeContainer
        {
            StartFailure = new OperationCanceledException(),
            DisposeFailure = removalFails ? new InvalidOperationException("removal failed") : null,
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            StartAsync(new Queue<FakeContainer>([cancelled])));

        Assert.Same(cancelled.StartFailure, error);
        Assert.Equal(1, cancelled.Disposals);
    }

    [Fact]
    public async Task RecordsNothingWhenTheFirstAttemptStarts()
    {
        await StartAsync(new Queue<FakeContainer>([new FakeContainer()]));

        Assert.Empty(Directory.GetFiles(_evidence));
    }

    private Task<(IContainer Container, int Port)> StartAsync(Queue<FakeContainer> containers)
    {
        var port = 40000;
        return FixedPortContainer.StartAsync(_ => containers.Dequeue().Object, () => ++port, _evidence);
    }

    private (string?, int?)[] Records() => File.ReadAllLines(Assert.Single(Directory.GetFiles(_evidence)))
        .Select(line => JsonDocument.Parse(line).RootElement)
        .Select(record => (record.GetProperty("phase").GetString(),
            record.GetProperty("attempt").ValueKind == JsonValueKind.Null
                ? (int?)null
                : record.GetProperty("attempt").GetInt32()))
        .ToArray();

    private static FakeContainer Fails(string response) => new()
    {
        StartFailure = new DockerApiException(HttpStatusCode.InternalServerError, response),
    };

    private sealed class FakeContainer
    {
        public FakeContainer()
        {
            Object = DispatchProxy.Create<IContainer, ContainerProxy>();
            ((ContainerProxy)Object).Owner = this;
        }

        public IContainer Object { get; }
        public Exception? StartFailure { get; init; }
        public Exception? DisposeFailure { get; set; }
        public int Disposals { get; set; }
    }

    /// <summary>IContainer is large; the helper only starts and disposes it.</summary>
    public class ContainerProxy : DispatchProxy
    {
        internal object Owner { get; set; } = null!;

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var owner = (FakeContainer)Owner;
            switch (targetMethod?.Name)
            {
                case nameof(IContainer.StartAsync):
                    return owner.StartFailure is null ? Task.CompletedTask : Task.FromException(owner.StartFailure);
                case nameof(IAsyncDisposable.DisposeAsync):
                    owner.Disposals++;
                    return owner.DisposeFailure is null
                        ? ValueTask.CompletedTask
                        : ValueTask.FromException(owner.DisposeFailure);
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
