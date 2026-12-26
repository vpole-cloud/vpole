// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Domain;
using Xunit;

namespace Pole.Features.GitProviders.Tests;

public sealed class GitHubInstallationChecksTests
{
    [Fact]
    public async Task InstallationThatIsNotCheckedInTimeStaysInTheList()
    {
        var clock = new ManualTimeProvider();
        var client = new GitHubAppClient(
            new HttpClient(new StallingCountHandler(clock)),
            new GitHubAppOptions { ApiBaseUrl = "https://api.test", WebBaseUrl = "https://github.test" },
            () => "app-jwt",
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System);
        var checks = new GitHubInstallationChecks(client, clock, NullLogger<GitHubInstallationChecks>.Instance);

        var result = await checks.CheckAllAsync("user-token", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        var installation = Assert.Single(result.Items);
        Assert.Equal(GitHubInstallationStatus.CheckFailed, installation.Status);
        Assert.Null(installation.RepositoryCount);
    }

    /// <summary>Answers the list, and lets the time run out while the repositories are counted.</summary>
    private sealed class StallingCountHandler(
        ManualTimeProvider clock
    ) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/user/installations")
            {
                clock.EndTimers();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "total_count": 1,
                      "installations": [
                        { "id": 1, "account": { "id": 11, "login": "org", "type": "Organization" }, "repository_selection": "selected", "permissions": { "contents": "read" }, "suspended_at": null, "html_url": null }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<Action> _timers = [];

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            _timers.Add(() => callback(state));
            return new Timer();
        }

        public void EndTimers() => _timers.ForEach(end => end());

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
