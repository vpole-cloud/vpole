// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Text.Json;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed class MongoStartupTests
{
    private const string AddressLine
        = """2026-12-26T19:33:40.8772320Z {"s":"E","id":20568,"attr":{"error":{"code":9001,"errmsg":"Cannot assign requested address"}}}""";

    private const string AddressError = "MongoDB error: event=20568, code=9001, cause=address-unavailable";

    [Theory]
    [InlineData("Address already in use", "address-in-use")]
    [InlineData("Permission denied", "permission-denied")]
    [InlineData("No space left on device", "disk-full")]
    [InlineData("Cannot assign requested address", "address-unavailable")]
    [InlineData("sensitive native payload", "unclassified")]
    public void Native_errors_expose_only_numeric_codes_and_known_categories(string message, string category)
    {
        var line = JsonSerializer.Serialize(
            new
            {
                s = "E",
                id = 20568,
                msg = "private message",
                context = "private context",
                attr = new { error = new { code = 9001, codeName = "private code name", errmsg = message } },
            });

        var error = Assert.IsType<MongoStartupError>(MongoStartupError.Parse(line));

        Assert.Equal(20568, error.EventId);
        Assert.Equal(9001, error.Code);
        Assert.Equal(category, error.Cause);
        Assert.Equal($"MongoDB error: event=20568, code=9001, cause={category}", error.ToString());
    }

    [Fact]
    public void String_errors_and_missing_native_codes_are_supported_without_exposing_the_payload()
    {
        var error = MongoStartupError.Parse(
            """{"s":"F","id":23024,"attr":{"error":"Permission denied: secret-path"}}""");

        Assert.Equal("MongoDB error: event=23024, code=none, cause=permission-denied", error?.ToString());
    }

    [Fact]
    public void A_line_with_the_timestamp_that_Aspire_adds_is_recognized()
    {
        Assert.Equal(AddressError, MongoStartupError.Parse(AddressLine)?.ToString());
    }

    [Theory]
    [InlineData(22435, 13, "permission-denied")]
    [InlineData(22435, 28, "disk-full")]
    [InlineData(22435, -31804, "unclassified")]
    // The same numbers in another event are not known to be errors of the operating system.
    [InlineData(20557, 13, "unclassified")]
    [InlineData(20557, 28, "unclassified")]
    public void Only_the_storage_engine_event_gives_its_error_numbers_a_cause(
        long id,
        int number,
        string cause)
    {
        var error = MongoStartupError.Parse(
            $$"""{"s":"E","c":"WT","id":{{id}},"attr":{"error":{{number}},"message":"open: secret-path"} }""");

        Assert.Equal($"MongoDB error: event={id}, code={number}, cause={cause}", error?.ToString());
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("{\"s\":\"I\",\"id\":1}")]
    [InlineData("{\"s\":false,\"id\":1}")]
    [InlineData("{\"s\":\"E\",\"id\":\"secret\"}")]
    [InlineData("{\"s\":\"E\",\"id\":9223372036854775808}")]
    public void Non_errors_or_malformed_frames_do_not_replace_the_original_startup_failure(string line) =>
        Assert.Null(MongoStartupError.Parse(line));

    [Fact]
    public void Oversized_native_lines_are_ignored() => Assert.Null(MongoStartupError.Parse(new string('x', 16_385)));

    [Fact]
    public async Task Late_errors_of_a_log_that_never_ends_are_described_without_waiting_for_the_limit()
    {
        var description = await MongoStartupError.DescribeAsync(Log(), TimeSpan.FromMinutes(1))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal($"{AddressError}; MongoDB error: event=23092, code=none, cause=unclassified", description);

        static async IAsyncEnumerable<string> Log(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return "the container runtime writes first";
            await Task.Delay(100, cancellationToken);
            yield return AddressLine;
            yield return AddressLine;
            yield return """{"s":"F","id":23092}""";
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public async Task A_log_without_an_error_ends_at_the_limit()
    {
        var description = await MongoStartupError.DescribeAsync(Log(), TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("MongoDB native error details unavailable.", description);

        static async IAsyncEnumerable<string> Log(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return "password-canary";
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false, "MongoDB native error details unavailable.")]
    [InlineData(true, AddressError)]
    public async Task A_log_that_breaks_keeps_the_errors_read_before(bool afterAnError, string expected)
    {
        Assert.Equal(expected, await MongoStartupError.DescribeAsync(Log(), TimeSpan.FromMinutes(1)));

        async IAsyncEnumerable<string> Log()
        {
            await Task.Yield();
            if (afterAnError)
                yield return AddressLine;
            throw new InvalidOperationException("password-canary");
        }
    }

    [Fact]
    public async Task At_most_eight_errors_are_described()
    {
        var log = Enumerable.Range(1, 20).Select(id => $$"""{"s":"E","id":{{id}} }""").ToAsyncEnumerable();

        var description = await MongoStartupError.DescribeAsync(log, TimeSpan.FromMinutes(1));

        Assert.Equal(8, description.Split("; ").Length);
    }

    [Fact]
    public async Task Running_mongo_that_exits_while_the_API_is_waiting_fails_startup_promptly()
    {
        var api = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mongoExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = PoleE2EFixture.WaitForStartupAsync(Task.CompletedTask, api.Task, mongoExited.Task);
        Assert.False(startup.IsCompleted);

        mongoExited.SetResult();

        var error
            = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("MongoDB exited before the API was ready.", error.Message);
        Assert.False(api.Task.IsCompleted);
    }

    [Fact]
    public async Task Healthy_API_completes_startup_while_the_mongo_terminal_watcher_is_still_pending()
    {
        var mongoExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await PoleE2EFixture.WaitForStartupAsync(Task.CompletedTask, Task.CompletedTask, mongoExited.Task)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(mongoExited.Task.IsCompleted);
    }

    [Fact]
    public async Task Original_startup_failure_is_preserved_while_dependencies_are_still_pending()
    {
        var failure = new InvalidOperationException("controlled startup failure");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PoleE2EFixture.WaitForStartupAsync(Task.FromException(failure), pending.Task, pending.Task)
                .WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Same(failure, error);
    }
}
