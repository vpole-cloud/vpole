// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Coordination;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <remarks>These calls come through a real HTTP server, because only it knows whether a body follows.</remarks>
public sealed partial class FunctionCallDuringScaleDownTests
{
    private const int MaxCalls = 100;
    private const int MaxBodyBytes = 1_048_576;
    private const int MaxBodiesOfUnknownLength = 16;

    [Theory]
    [InlineData(FunctionExposure.Public, "1.1", false)]
    [InlineData(FunctionExposure.Public, "1.1", true)]
    [InlineData(FunctionExposure.Public, "2.0", false)]
    [InlineData(FunctionExposure.Internal, "1.1", false)]
    public async Task Calls_without_a_body_wait_for_the_pod_up_to_the_limit_of_calls(
        FunctionExposure exposure,
        string httpVersion,
        bool offersUpgrade)
    {
        const int refusedCalls = 20;
        var function = CreateStoppedFunction();
        await using var server = await FunctionServer.StartAsync(function, Version.Parse(httpVersion));

        var calls = Enumerable.Range(0, MaxCalls + refusedCalls)
            .Select(_ => server.CallAsync(exposure, offersUpgrade: offersUpgrade))
            .ToArray();
        await WaitUntilAnsweredAsync(calls, refusedCalls);

        Assert.All(calls.Where(call => call.IsCompleted), call => AssertPendingLimitExceeded(call.Result));
        await AssertPendingAsync(function, MaxCalls, bytes: 0);

        function.Cluster.StartWrittenPods();
        var answers = await Task.WhenAll(calls);

        Assert.Equal(MaxCalls, answers.Count(answer => answer == AnswerOf("pod-1")));
        Assert.All(function.Agent.ReceivedBodies, Assert.Null);
        await AssertPendingAsync(function, calls: 0, bytes: 0);
    }

    [Theory]
    [InlineData("1.1")]
    [InlineData("2.0")]
    public async Task Body_of_unknown_length_reserves_the_largest_size_until_the_pod_has_it(string httpVersion)
    {
        const int refusedCalls = 4;
        var function = CreateStoppedFunction();
        await using var server = await FunctionServer.StartAsync(function, Version.Parse(httpVersion));

        var calls = Enumerable.Range(0, MaxBodiesOfUnknownLength + refusedCalls)
            .Select(_ => server.CallAsync(FunctionExposure.Public, new BodyOfUnknownLength("order"u8.ToArray())))
            .ToArray();
        await WaitUntilAnsweredAsync(calls, refusedCalls);

        Assert.All(calls.Where(call => call.IsCompleted), call => AssertPendingLimitExceeded(call.Result));
        await AssertPendingAsync(function, MaxBodiesOfUnknownLength, MaxBodiesOfUnknownLength * (long)MaxBodyBytes);

        function.Cluster.StartWrittenPods();
        var answers = await Task.WhenAll(calls);

        Assert.Equal(MaxBodiesOfUnknownLength, answers.Count(answer => answer == AnswerOf("pod-1")));
        Assert.Equal(MaxBodiesOfUnknownLength, function.Agent.ReceivedBodies.Count);
        Assert.All(function.Agent.ReceivedBodies, body => Assert.Equal("order"u8.ToArray(), body));
        await AssertPendingAsync(function, calls: 0, bytes: 0);
    }

    [Fact]
    public async Task Body_of_unknown_length_cannot_be_larger_than_the_limit()
    {
        var function = CreateStoppedFunction();
        await using var server = await FunctionServer.StartAsync(function, HttpVersion.Version11);

        var answer = await server.CallAsync(
            FunctionExposure.Public,
            new BodyOfUnknownLength(new byte[MaxBodyBytes + 1]));

        Assert.Equal(413, answer.Status);
        Assert.Contains("\"request_body_too_large\"", answer.Body, StringComparison.Ordinal);
        Assert.Empty(function.Cluster.Written);
        await AssertPendingAsync(function, calls: 0, bytes: 0);
    }

    private Function CreateStoppedFunction() => new(silo.Client, pods: 0) { Cluster = { StartsPods = false } };

    private static void AssertPendingLimitExceeded(Answer answer)
    {
        Assert.Equal(429, answer.Status);
        Assert.Contains("\"pending_limit_exceeded\"", answer.Body, StringComparison.Ordinal);
    }

    /// <summary>Fails when more calls than expected are answered while the function still starts.</summary>
    private static async Task WaitUntilAnsweredAsync(Task<Answer>[] calls, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (calls.Count(call => call.IsCompleted) < expected)
            await Task.Delay(20, timeout.Token);
        await Task.Delay(LongEnoughToAnswer);
        Assert.Equal(expected, calls.Count(call => call.IsCompleted));
    }

    /// <summary>Compares both limiters: the one of this server and the coordinator of all servers.</summary>
    private async Task AssertPendingAsync(
        Function function,
        int calls,
        long bytes)
    {
        var (app, revision) = (function.Target.App, function.Target.Revision);
        var onServer = function.PendingCalls.GetSnapshot($"{app.TenantId}/{app.Id}/{revision.Id}");
        Assert.Equal((calls, bytes), (onServer.Requests, onServer.Bytes));

        // The coordinator hears about a call later than this server, and about its end after the caller has the answer.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var key = new FunctionRevisionCoordinationKey(app.TenantId, app.Id, revision.Id);
        var everywhere = (await silo.Client.GetSnapshotAsync(key, timeout.Token)).Admissions;
        while (everywhere.Requests != calls)
        {
            await Task.Delay(20, timeout.Token);
            everywhere = (await silo.Client.GetSnapshotAsync(key, timeout.Token)).Admissions;
        }

        Assert.Equal((calls, bytes), (everywhere.Requests, everywhere.Bytes));
    }

    /// <summary>Kestrel with a public and an internal port in front of the gateway.</summary>
    private sealed class FunctionServer(
        WebApplication application,
        HttpClient client,
        Function function,
        Version httpVersion
    ) : IAsyncDisposable
    {
        public static async Task<FunctionServer> StartAsync(Function function, Version httpVersion)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server =>
            {
                var protocols = httpVersion.Major == 2 ? HttpProtocols.Http2 : HttpProtocols.Http1;
                for (var port = 0; port < 2; port++)
                    server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocols);
            });
            var application = builder.Build();
            application.Run(function.InvokeAsync);
            await application.StartAsync();

            var ports = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses
                .Select(address => new Uri(address).Port)
                .ToArray();
            function.Options.PublicPort = ports[0];
            function.Options.InternalPort = ports[1];
            var client = new HttpClient(new SocketsHttpHandler { EnableMultipleHttp2Connections = true });
            return new FunctionServer(application, client, function, httpVersion);
        }

        public async Task<Answer> CallAsync(
            FunctionExposure exposure,
            HttpContent? body = null,
            bool offersUpgrade = false)
        {
            var port = exposure == FunctionExposure.Public
                ? function.Options.PublicPort
                : function.Options.InternalPort;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/")
            {
                Content = body,
                Version = httpVersion,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            if (offersUpgrade)
            {
                // Some proxies add these headers to every call.
                request.Headers.Connection.Add("Upgrade");
                request.Headers.Upgrade.ParseAdd("websocket");
            }

            using var response = await client.SendAsync(request);
            return new Answer(
                (int)response.StatusCode,
                await response.Content.ReadAsStringAsync(),
                response.Headers.RetryAfter?.ToString());
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await application.DisposeAsync();
        }
    }

    /// <summary>Goes out in chunks over HTTP/1.1, and without a Content-Length over HTTP/2.</summary>
    private sealed class BodyOfUnknownLength(
        byte[] bytes
    ) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
