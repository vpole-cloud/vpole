// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using System.Runtime.CompilerServices;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed class ApiErrorsTests
{
    private const string Time = "2026-12-29T08:23:03.7280000Z ";
    private const string Fail = Time + "\e[41m\e[30mfail\e[39m\e[22m\e[49m: ";

    // The lines of a real log, read through Aspire, with canaries in every place that the API fills.
    private static readonly string[] Failure =
    [
        $"{Fail}Pole.Features.SourceBuilds.Application.Jobs.SourceBuildJobExecutor[0]",
        $"{Time}      Build id-canary failed for password=canary",
        $"{Time}      \e[41m\e[30mfail\e[39m\e[22m\e[49m: Forged.Canary[0]",
        $"{Time}      fail: Forged.Canary[0]",
        $"{Time}      Pole.Features.GitProviders.GitHubApiException: Bearer canary",
        $"{Time}       ---> System.Net.Http.HttpRequestException: mongodb://user:canary@192.0.2.1",
        $"{Time}         at imitated in a message in /tmp/src/canary/token.cs:line 5",
        $"{Time}         at imitated in a message in /tmp/src/../canary.cs:line 5",
        $"{Time}         at StackExchange.Redis.ConnectionMultiplexer.Connect() in /_/src/StackExchange.Redis/ConnectionMultiplexer.cs:line 673",
        $"{Time}         at Pole.Features.GitProviders.Client.Send() in /home/canary/src/features/GitProviders/GitProviders.Application/ProviderOperations/GitProviderOperation.cs:line 41",
        $"{Time}         --- End of inner exception stack trace ---",
        $"{Time}         at Pole.Features.SourceBuilds.Job.Run() in /home/canary/src/features/SourceBuilds/SourceBuilds.Application/Jobs/SourceBuildJobExecutor.cs:line 12",
    ];

    private const string FailureError
        = "API error: level=fail, logger=SourceBuildJobExecutor, exceptions=GitHubApiException+HttpRequestException, at=src/features/GitProviders/GitProviders.Application/ProviderOperations/GitProviderOperation.cs:41";

    [Fact]
    public async Task An_error_shows_only_type_names_and_the_deepest_location_in_our_source()
    {
        Assert.Equal(FailureError, await DescribeAsync(Failure));
    }

    [Theory]
    [InlineData("\e[40m\e[1m\e[33mwarn\e[39m\e[22m\e[49m: Pole.Reconciler[0]")]
    [InlineData("\e[40m\e[32minfo\e[39m\e[22m\e[49m: Pole.Reconciler[0]")]
    [InlineData("fail: canary")]
    [InlineData("Unhandled exception. System.InvalidOperationException: canary")]
    [InlineData("[sys] Starting process...: Cmd = canary")]
    public async Task Other_lines_are_no_error_and_end_the_one_before(string line)
    {
        var text = await DescribeAsync(
        [
            $"{Fail}Pole.Startup[7]",
            $"{Time}      canary",
            Time + line,
            $"{Time}      System.TimeoutException: canary",
        ]);

        Assert.Equal("API error: level=fail, logger=Startup, exceptions=none, at=none", text);
    }

    [Theory]
    [InlineData("Pole.Startup`1", "unlisted")]
    [InlineData("canary password=1", "unlisted")]
    [InlineData("Startup", "Startup")]
    public async Task A_logger_that_is_not_a_type_name_is_not_shown(string category, string expected)
    {
        Assert.Equal(
            $"API error: level=fail, logger={expected}, exceptions=none, at=none",
            await DescribeAsync([$"{Fail}{category}[0]"]));
    }

    [Fact]
    public async Task A_location_outside_of_our_source_is_not_shown()
    {
        Assert.Equal(
            "API error: level=fail, logger=Startup, exceptions=none, at=none",
            await DescribeAsync(
            [
                $"{Fail}Pole.Startup[0]",
                $"{Time}         at Library.Run() in /_/src/Library/Canary.cs:line 1",
                $"{Time}         at Library.Run() in /_/src/../global.cs:line 1",
            ]));
    }

    [Fact]
    public async Task The_last_eight_different_errors_are_shown()
    {
        var lines = Enumerable.Range(1, 12).Append(6).Select(number => $"{Fail}Pole.Logger{number}[0]");

        var loggers = (await DescribeAsync(lines)).Split('\n').Select(error => error.Split(", ")[1]);

        Assert.Equal(new[] { 5, 7, 8, 9, 10, 11, 12, 6 }.Select(number => $"logger=Logger{number}"), loggers);
    }

    [Fact]
    public async Task A_log_that_is_late_is_read_once_more()
    {
        var reads = 0;

        var text = await ApiErrors.DescribeAsync(
            () => (++reads == 1 ? [] : Failure).ToAsyncEnumerable(),
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMilliseconds(1),
            CancellationToken.None);

        Assert.Equal(FailureError, text);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Both_reads_share_the_budget()
    {
        var text = await ApiErrors.DescribeAsync(
                () => AsyncEnumerable.Empty<string>(),
                TimeSpan.FromMilliseconds(50),
                TimeSpan.FromMinutes(5),
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_log_that_breaks_or_never_ends_keeps_the_errors_read_before(bool breaks)
    {
        var text = await ApiErrors.DescribeAsync(
                () => Log(),
                TimeSpan.FromMilliseconds(500),
                TimeSpan.Zero,
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(FailureError, text);

        async IAsyncEnumerable<string> Log([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var line in Failure)
                yield return line;
            if (breaks)
                throw new InvalidOperationException("password-canary");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public async Task Neither_a_missing_log_nor_a_cancelled_scenario_throws()
    {
        Assert.Equal(
            "",
            await ApiErrors.DescribeAsync(
                () => throw new InvalidOperationException("password-canary"),
                TimeSpan.FromMinutes(1),
                TimeSpan.Zero,
                CancellationToken.None));
        Assert.Equal(
            "",
            await ApiErrors.DescribeAsync(
                () => AsyncEnumerable.Empty<string>(),
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1),
                new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData("BuildKitBuildRejected", "BuildKitBuildRejected")]
    [InlineData(null, "none")]
    [InlineData("canary\nAPI failure: code=Forged", "unlisted")]
    public void The_code_and_the_errors_are_the_last_lines(string? code, string expected)
    {
        Assert.Equal(
            $"Build failed.\nAPI failure: code={expected}\n{FailureError}",
            ApiErrors.AppendTo("Build failed.", code, FailureError));
        Assert.Equal($"Build failed.\nAPI failure: code={expected}", ApiErrors.AppendTo("Build failed.", code, ""));
    }

    [Fact]
    public async Task The_log_of_a_process_is_found_through_Aspire()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions
            {
                Args = [],
                AssemblyName = Assembly.Load("Pole.AppHost").FullName,
                DisableDashboard = true,
            });
        var server = builder.AddExecutable(
            "pole-server",
            "/bin/sh",
            Path.GetTempPath(),
            "-c",
            "trap 'exit 0' TERM INT; printf '%s\\n' \"$@\"; while :; do sleep 1; done",
            "api-child");
        foreach (var line in Failure)
            server.WithArgs(line[Time.Length..]);
        var application = builder.Build();
        var cleanup = new TestResourceScope("API error log", TimeSpan.FromSeconds(15));
        cleanup.Defer("dispose the application", _ => application.DisposeAsync().AsTask());
        cleanup.Defer("stop the application", token => application.StopAsync(token));
        await cleanup.RunAsync(async () =>
        {
            await application.StartAsync(budget.Token);
            await application.ResourceNotifications.WaitForResourceAsync(
                server.Resource.Name,
                KnownResourceStates.Running,
                budget.Token);

            var text = await PoleE2EFixture.DescribeServerErrorsAsync(application, budget.Token);

            Assert.Equal(FailureError, text);
        });
    }

    private static Task<string> DescribeAsync(IEnumerable<string> lines) => ApiErrors.DescribeAsync(
        lines.ToAsyncEnumerable,
        TimeSpan.FromMinutes(1),
        TimeSpan.Zero,
        CancellationToken.None);
}
