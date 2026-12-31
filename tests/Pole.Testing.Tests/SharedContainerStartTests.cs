// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Docker.DotNet;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class SharedContainerStartTests : IDisposable
{
    private readonly string _evidence = Directory.CreateTempSubdirectory("pole-shared-start-").FullName;

    public void Dispose() => Directory.Delete(_evidence, recursive: true);

    [Fact]
    public async Task TriesAServerErrorAgainWithANewContainerAndRecordsTheFailedAttempt()
    {
        var failed = Fails(HttpStatusCode.InternalServerError);
        var good = new FakeContainer();
        await using var start = Start([failed, good]);

        Assert.Same(good.Object, await start.GetAsync(CancellationToken.None));

        Assert.Equal((1, 0), (failed.Disposals, good.Disposals));
        Assert.Equal(
            [
                "Started", "ContainerStarting 1", "ContainerAttemptFailed 1 500", "ContainerStarting 2",
                "ContainerStarted 2"
            ],
            Records());
        Assert.DoesNotContain(
            "canary",
            File.ReadAllText(Assert.Single(Directory.GetFiles(_evidence))),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartsOneMoreRoundForTheNextTestAndThenKeepsTheLastError()
    {
        var containers = Enumerable.Range(0, 6).Select(_ => Fails(HttpStatusCode.ServiceUnavailable)).ToArray();
        await using var start = Start([.. containers, new FakeContainer()]);

        var first = await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None));
        var second = await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None));
        var third = await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None));

        Assert.Same(containers[2].StartFailure, first);
        Assert.Same(containers[5].StartFailure, second);
        Assert.Same(second, third);
        Assert.All(containers, container => Assert.Equal(1, container.Disposals));
        Assert.Equal("ContainerAttemptFailed 6 503", Records()[^1]);
        Assert.Equal(
            6,
            Records().Count(record => record.StartsWith("ContainerAttemptFailed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ASecondRoundCanSucceedForAllLaterTests()
    {
        var good = new FakeContainer();
        await using var start = Start(
            [.. Enumerable.Range(0, 3).Select(_ => Fails(HttpStatusCode.InternalServerError)), good]);

        await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None));

        Assert.Same(good.Object, await start.GetAsync(CancellationToken.None));
        Assert.Same(good.Object, await start.GetAsync(CancellationToken.None));
        Assert.Equal("ContainerStarted 4", Records()[^1]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task DoesNotRepeatAnotherAnswerInTheSameRound(HttpStatusCode status)
    {
        var failed = Fails(status);
        await using var start = Start([failed, new FakeContainer()]);

        Assert.Same(
            failed.StartFailure,
            await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None)));

        Assert.Equal(["Started", "ContainerStarting 1", $"ContainerAttemptFailed 1 {(int)status}"], Records());
    }

    [Fact]
    public async Task StopsWhenTheFailedContainerCannotBeRemovedAndReportsItAtTheEnd()
    {
        var failed = Fails(HttpStatusCode.InternalServerError);
        failed.DisposeFailure = new InvalidOperationException("removal failed");
        var start = Start([failed, new FakeContainer()]);

        for (var test = 0; test < 2; test++)
            Assert.Same(
                failed.StartFailure,
                await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None)));

        Assert.Same(
            failed.DisposeFailure,
            await Assert.ThrowsAsync<InvalidOperationException>(() => start.DisposeAsync().AsTask()));
        Assert.Equal(1, failed.Disposals);
    }

    [Fact]
    public async Task ReportsATimeoutWhenTheRoundTakesTooLong()
    {
        var slow = new FakeContainer { Start = token => Task.Delay(Timeout.Infinite, token) };
        await using var start = Start([slow, new FakeContainer()], TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() => start.GetAsync(CancellationToken.None));

        Assert.Equal(1, slow.Disposals);
        Assert.Equal("ContainerAttemptFailed 1", Records()[^1]);
    }

    [Fact]
    public async Task ReportsTheOriginalErrorWhenTheRoundEndsDuringThePause()
    {
        var failed = Fails(HttpStatusCode.InternalServerError);
        await using var start = Start(
            [failed, new FakeContainer()],
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMinutes(5));

        Assert.Same(
            failed.StartFailure,
            await Assert.ThrowsAsync<DockerApiException>(() => start.GetAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task ACancelledTestDoesNotStopTheStartForTheOthers()
    {
        var release = new TaskCompletionSource();
        var slow = new FakeContainer { Start = token => release.Task.WaitAsync(token) };
        await using var start = Start([slow]);
        using var cancelled = new CancellationTokenSource();
        var first = start.GetAsync(cancelled.Token);
        var second = start.GetAsync(CancellationToken.None);

        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();

        Assert.Same(slow.Object, await second);
    }

    [Fact]
    public async Task DisposalEndsARunningStartAndRemovesItsContainer()
    {
        var entered = new TaskCompletionSource();
        var slow = new FakeContainer
        {
            Start = token =>
            {
                entered.SetResult();
                return Task.Delay(Timeout.Infinite, token);
            },
        };
        var start = Start([slow]);
        var waiting = start.GetAsync(CancellationToken.None);
        await entered.Task;

        await start.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, slow.Disposals);
        Assert.Throws<ObjectDisposedException>(() => { _ = start.GetAsync(CancellationToken.None); });
    }

    [Fact]
    public async Task DisposalRemovesTheStartedContainerOnce()
    {
        var good = new FakeContainer();
        var start = Start([good]);
        await start.GetAsync(CancellationToken.None);

        await start.DisposeAsync();
        await start.DisposeAsync();

        Assert.Equal(1, good.Disposals);
    }

    private SharedContainerStart Start(
        IEnumerable<FakeContainer> containers,
        TimeSpan? limit = null,
        TimeSpan? pause = null)
    {
        var queue = new Queue<FakeContainer>(containers);
        return new SharedContainerStart(
            "shared container",
            () => queue.Dequeue().Object,
            new SharedContainerStartOptions
            {
                EvidenceDirectory = _evidence,
                Pause = pause ?? TimeSpan.FromMilliseconds(1),
                RoundLimit = limit ?? TimeSpan.FromMinutes(1),
            });
    }

    private string[] Records() => ContainerStartRecords.Read(_evidence, "attempt", "status");

    private static FakeContainer Fails(HttpStatusCode status) => new()
    {
        StartFailure = new DockerApiException(status, "runtime-canary"),
    };
}

internal static class ContainerStartRecords
{
    public static string[] Read(string directory, params string[] fields) => File
        .ReadAllLines(Assert.Single(Directory.GetFiles(directory)))
        .Select(line => JsonDocument.Parse(line).RootElement)
        .Select(record => string.Join(
            " ",
            fields.Prepend("phase")
                .Select(field => record.GetProperty(field))
                .Where(value => value.ValueKind != JsonValueKind.Null)))
        .ToArray();
}
