// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Pole.Testing.Tests;

/// <summary>
///     The real library against a fake runtime. The steps come from names of its methods, so an update that renames one
///     must fail here. The cleanup helper is static, so these tests do not run beside others that start containers.
/// </summary>
[Collection(CollectionName)]
[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class ContainerStartFailureTests : IAsyncLifetime
{
    private const string CollectionName = "container runtime";
    private readonly string _evidence = Directory.CreateTempSubdirectory("pole-container-start-").FullName;
    private readonly bool _helperEnabled = TestcontainersSettings.ResourceReaperEnabled;
    private FakeContainerRuntime? _runtime;

    public Task InitializeAsync()
    {
        Assert.True(ResourceReaper.IsUnavailable);
        // Podman runs without the helper, but CI uses Docker.
        TestcontainersSettings.ResourceReaperEnabled = true;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_runtime is not null)
        {
            // The next test must start with a process that has no helper, also when this one failed.
            if (!ResourceReaper.IsUnavailable)
                await StopHelperAsync(_runtime);
            await _runtime.DisposeAsync();
        }

        TestcontainersSettings.ResourceReaperEnabled = _helperEnabled;
        Directory.Delete(_evidence, recursive: true);
    }

    // The library itself repeats a pull with a server error twice, and ignores the first failed version request, which is
    // only for its log. So some steps need more than one failed answer to fail one attempt.
    [Theory]
    [InlineData("helper version", 2, "runtime-version")]
    [InlineData("helper lookup", 1, "helper-image")]
    [InlineData("helper pull", 3, "helper-image")]
    [InlineData("helper create", 1, "helper-create")]
    [InlineData("helper start", 1, "helper-start")]
    [InlineData("container lookup", 1, "image-lookup")]
    [InlineData("container pull", 3, "image-pull")]
    [InlineData("container create", 1, "create")]
    [InlineData("container start", 1, "start")]
    public async Task TheNextAttemptSucceedsAfterAServerErrorAtAnyStep(
        string request,
        int answers,
        string step)
    {
        var runtime = _runtime = await FakeContainerRuntime.StartAsync(request, answers);
        await using (var start = Start(runtime))
        {
            var container = await start.GetAsync(CancellationToken.None);

            Assert.Equal(TestcontainersStates.Running, container.State);
            Assert.False(ResourceReaper.IsUnavailable);
            Assert.Equal(2, runtime.ContainerImages.Count());
        }

        Assert.Equal(
            [
                "Started", "ContainerStarting 1", $"ContainerAttemptFailed 1 500 {step} unlisted",
                "ContainerStarting 2",
                "ContainerStarted 2",
            ],
            Records());
        Assert.DoesNotContain(
            FakeContainerRuntime.Canary,
            File.ReadAllText(Assert.Single(Directory.GetFiles(_evidence))),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeatDoesNotHelpWhenTheRuntimeKeepsTheNameOfTheFailedHelper()
    {
        var runtime = _runtime = await FakeContainerRuntime.StartAsync("helper start", 1, keepsFailedHelper: true);
        await using var start = Start(runtime);

        var error = await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None));

        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal(
            [
                "Started", "ContainerStarting 1", "ContainerAttemptFailed 1 500 helper-start unlisted",
                "ContainerStarting 2",
                "ContainerAttemptFailed 2 409 helper-create unlisted",
            ],
            Records());
    }

    [Fact]
    public async Task AContainerThatDoesNotAnswerIsNotRepeated()
    {
        var runtime = _runtime = await FakeContainerRuntime.StartAsync("", 0);
        await using var start = Start(
            runtime,
            Wait.ForUnixContainer()
                .UntilMessageIsLogged("never", strategy => strategy.WithTimeout(TimeSpan.FromMilliseconds(100))));

        await Assert.ThrowsAsync<TimeoutException>(() => start.GetAsync(CancellationToken.None));

        Assert.Equal(["Started", "ContainerStarting 1", "ContainerAttemptFailed 1 answer unlisted"], Records());
    }

    [Fact]
    public async Task ReportsAFailedContainerThatTheRuntimeDidNotRemove()
    {
        var runtime = _runtime = await FakeContainerRuntime.StartAsync("container delete", 1);
        var start = Start(
            runtime,
            Wait.ForUnixContainer()
                .UntilMessageIsLogged("never", strategy => strategy.WithTimeout(TimeSpan.FromMilliseconds(100))));

        await Assert.ThrowsAsync<TimeoutException>(() => start.GetAsync(CancellationToken.None));

        // The library ignores another disposal of the same container, so only the first error can say this.
        await Assert.ThrowsAsync<DockerApiException>(() => start.DisposeAsync().AsTask());
        Assert.Equal(2, runtime.ContainerImages.Count());
    }

    [Theory]
    [InlineData("toomanyrequests: canary", "pull-limit")]
    [InlineData("Get https://registry-1.docker.io/v2/canary: 429 Too Many Requests", "pull-limit")]
    [InlineData("failed to bind host port 0.0.0.0:40001/tcp: address already in use", "port-in-use")]
    [InlineData("Get https://mcr.microsoft.com/v2/: net/http: TLS handshake timeout", "image-pull")]
    [InlineData("Get https://mcr.microsoft.com/v2/: canary", "image-registry")]
    [InlineData("canary", "unlisted")]
    public void NamesTheCauseOnlyForAKnownText(string response, string cause) => Assert.Equal(
        cause,
        ContainerStartFailure.Cause(new DockerApiException(HttpStatusCode.InternalServerError, response)));

    [Fact]
    public void AnErrorWithoutAnAnswerOfTheRuntimeHasNoCauseAndIsNoServerError()
    {
        var error = new HttpRequestException("toomanyrequests canary");

        Assert.Equal(
            ("unlisted", "unlisted", null, false),
            (ContainerStartFailure.Cause(error), ContainerStartFailure.Step(error), ContainerStartFailure.Status(error),
                ContainerStartFailure.IsServerError(error)));
    }

    private SharedContainerStart Start(FakeContainerRuntime runtime, IWaitForContainerOS? wait = null) => new(
        "container start",
        () =>
        {
            var builder = new ContainerBuilder("registry-canary.test/image:1").WithDockerEndpoint(runtime.Endpoint);
            return (wait is null ? builder : builder.WithWaitStrategy(wait)).Build();
        },
        new SharedContainerStartOptions { EvidenceDirectory = _evidence, Pause = TimeSpan.FromMilliseconds(1) });

    private static async Task StopHelperAsync(FakeContainerRuntime runtime)
    {
        var helper = await ResourceReaper.GetAndStartDefaultAsync(
            new DockerEndpointAuthenticationConfiguration(new Uri(runtime.Endpoint)),
            NullLogger.Instance);
        await helper.DisposeAsync();
    }

    private string[] Records() => ContainerStartRecords.Read(_evidence, "attempt", "status", "step", "cause");
}
