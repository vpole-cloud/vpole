// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application.Diagnostics;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class RuntimeDiagnosticsApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TestProvider provider = new();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddSingleton(provider);
        services.AddSingleton(
            ResourceDeploymentObserverDescriptor.Create<TestProvider>(ResourceTypeId.Create("pole/runtime-test")));
        services.AddSingleton(
            new RuntimeDiagnosticsOptions { MaximumBytes = 4096, LifetimeSeconds = 10, OwnershipCheckSeconds = 1 });
    }

    private async Task<ResourceDeployment> SeedAsync(string? tenant = null)
    {
        var now = DateTime.UtcNow;
        var deployment = ResourceDeploymentFactory.Create(
            tenant ?? Data.TenantId,
            ResourceTypeId.Create("pole/runtime-test"),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ResolvedResourcePlacement.Create(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                "private-namespace-canary",
                1,
                1,
                null,
                null,
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                CreatedAtUtc = now,
            });
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(deployment);
        return deployment;
    }

    private static string Url(
        ResourceDeployment deployment,
        long? revision = null,
        string uid = "owned-uid",
        string container = "app",
        bool follow = true,
        int tail = 100) =>
        $"/api/v1/resource-deployments/{deployment.Id}/runtime-logs?instanceUid={uid}&container={container}&expectedRevision={revision ?? deployment.Revision}&follow={follow.ToString().ToLowerInvariant()}&tailLines={tail}";

    private static async Task<RuntimeLogFrame> FrameAsync(StreamReader reader) =>
        JsonSerializer.Deserialize<RuntimeLogFrame>(
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) ??
            throw new InvalidOperationException("Stream ended without a frame."),
            Json)!;

    [Fact]
    public async Task Viewer_can_read_owned_recent_output_and_foreign_stale_or_invalid_selection_never_opens()
    {
        var owned = await SeedAsync();
        var foreign = await SeedAsync(ObjectId.GenerateNewId().ToString());
        var tenant = await Fixture.DbContext.Tenants.Find(x => x.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer)),
            });
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(Url(foreign))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync(Url(owned, tail: 501))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await Client.GetAsync(Url(owned, revision: owned.Revision + 1))).StatusCode);
        Assert.Empty(provider.Sessions);
        Assert.Equal(
            "InstanceRemoved",
            (await (await Client.GetAsync(Url(owned, uid: "foreign-uid"))).Content
                .ReadFromJsonAsync<RuntimeLogsUnavailable>())!.Reason);
        Assert.Empty(provider.Sessions);
        provider.Block = false;
        using var response = await Client.GetAsync(Url(owned, follow: false));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var output = await response.Content.ReadAsStringAsync();
        Assert.Contains("controlled-runtime-marker", output);
        Assert.Contains("EndOfWindow", output);
        Assert.DoesNotContain("private-namespace-canary", output);
        Assert.True(Assert.Single(provider.Sessions).Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task Closing_response_cancels_upstream_and_gives_its_place_back()
    {
        var deployment = await SeedAsync();
        for (var i = 0; i <= RuntimeLogCapacity.PerTenant; i++)
        {
            using var response = await Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            Assert.Equal("Opened", (await FrameAsync(reader)).Kind);
            Assert.Contains("controlled-runtime-marker", (await FrameAsync(reader)).Text);
            var session = provider.Sessions.Last();
            // Receiving output does not guarantee the next upstream read has started.
            await session.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reader.Dispose();
            response.Dispose();
            await session.ReadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(RuntimeLogCapacity.PerTenant + 1, provider.Sessions.Count);
    }

    [Fact]
    public async Task Application_shutdown_cancels_and_disposes_the_upstream_without_waiting_for_the_stream_limit()
    {
        var deployment = await SeedAsync();
        using var response = await Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
            HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await FrameAsync(reader);
        await FrameAsync(reader);
        var session = Assert.Single(provider.Sessions);
        await session.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await StopApiAsync(shutdown.Token);
        await session.ReadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false, "InstanceReplaced")]
    [InlineData(true, "Superseded")]
    public async Task Follow_stops_with_explicit_instance_or_persisted_revision_change(
        bool revisionChanged,
        string expected)
    {
        var deployment = await SeedAsync();
        using var response = await Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
            HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await FrameAsync(reader);
        await FrameAsync(reader);
        if (revisionChanged)
            await Fixture.DbContext.ResourceDeployments.UpdateOneAsync(
                x => x.Id == deployment.Id,
                Builders<ResourceDeployment>.Update.Inc(x => x.Revision, 1));
        else
            provider.Replaced = true;
        var ended = await FrameAsync(reader);
        Assert.Equal("Ended", ended.Kind);
        Assert.Equal(expected, ended.Reason);
        await Assert.Single(provider.Sessions).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_tenant_at_its_limit_is_refused_blocks_no_other_tenant_and_gets_a_closed_place_back()
    {
        var deployment = await SeedAsync();
        var otherTenant = TenantFactory.Create("Other", ObjectId.GenerateNewId().ToString());
        await Fixture.DbContext.Tenants.InsertOneAsync(
            otherTenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(otherTenant.Id, Data.UserId, Data.UserEmail, TenantRole.Viewer)),
            });
        var foreign = await SeedAsync(otherTenant.Id);
        var responses = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < RuntimeLogCapacity.PerTenant; i++)
            {
                var response = await Client.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                    HttpCompletionOption.ResponseHeadersRead);
                responses.Add(response);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            using var refused = await Client.GetAsync(Url(deployment));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("CapacityBusy", (await refused.Content.ReadFromJsonAsync<RuntimeLogsUnavailable>())!.Reason);
            Assert.Equal(RuntimeLogCapacity.PerTenant, provider.Sessions.Count);

            Client.DefaultRequestHeaders.Remove("X-Pole-Tenant-ID");
            Client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", otherTenant.Id);
            using (var other = await Client.SendAsync(
                       new HttpRequestMessage(HttpMethod.Get, Url(foreign)),
                       HttpCompletionOption.ResponseHeadersRead))
            {
                Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            }

            Client.DefaultRequestHeaders.Remove("X-Pole-Tenant-ID");
            Client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", Data.TenantId);
            responses[0].Dispose();
            await provider.Sessions.First().Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var next = await OpenWhenCapacityIsReleasedAsync(deployment);
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    [Fact]
    public async Task A_log_that_fails_to_open_or_ends_gives_its_place_back()
    {
        var deployment = await SeedAsync();
        provider.Outage = true;
        for (var i = 0; i <= RuntimeLogCapacity.PerTenant; i++)
        {
            using var failed = await Client.GetAsync(Url(deployment));
            Assert.Equal(
                "TargetUnavailable",
                (await failed.Content.ReadFromJsonAsync<RuntimeLogsUnavailable>())!.Reason);
        }

        provider.Outage = false;
        provider.Block = false;
        for (var i = 0; i <= RuntimeLogCapacity.PerTenant; i++)
        {
            using var ended = await OpenWhenCapacityIsReleasedAsync(deployment);
            Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
            Assert.Contains("StreamEnded", await ended.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task The_place_is_free_when_the_reader_learns_that_the_log_ended()
    {
        var deployment = await SeedAsync();
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 1; i < RuntimeLogCapacity.PerTenant; i++)
                open.Add(
                    await Client.SendAsync(
                        new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                        HttpCompletionOption.ResponseHeadersRead));
            provider.Block = false;
            provider.CloseDelay = TimeSpan.FromMilliseconds(500);
            using var last = await Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await last.Content.ReadAsStreamAsync());
            while ((await FrameAsync(reader)).Kind != "Ended")
            {
            }

            // A page renews a log at once, and a tenant at its limit must not be refused for it.
            using var renewed = await Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        }
        finally
        {
            foreach (var response in open)
                response.Dispose();
        }
    }

    [Fact]
    public void Every_tenant_together_stays_within_the_limit_of_the_process_and_a_place_returns_once()
    {
        var capacity = new RuntimeLogCapacity();
        var places = Enumerable.Range(0, RuntimeLogCapacity.PerProcess)
            .Select(index => capacity.TryTake($"tenant-{index / RuntimeLogCapacity.PerTenant}"))
            .ToArray();
        Assert.DoesNotContain(null, places);
        Assert.Null(capacity.TryTake("another-tenant"));

        places[0]!.Dispose();
        places[0]!.Dispose();
        Assert.NotNull(capacity.TryTake("another-tenant"));
        Assert.Null(capacity.TryTake("another-tenant"));
    }

    /// <summary>The server gives the place back after it disposes the upstream, so the next read can still be refused.</summary>
    private async Task<HttpResponseMessage> OpenWhenCapacityIsReleasedAsync(ResourceDeployment deployment)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var response = await Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
                HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode != HttpStatusCode.Conflict || timeout.IsCancellationRequested)
                return response;
            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    [Fact]
    public async Task Target_transport_failure_during_follow_emits_safe_terminal_reason_and_disposes_upstream()
    {
        var deployment = await SeedAsync();
        using var response = await Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
            HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await FrameAsync(reader);
        await FrameAsync(reader);
        provider.Outage = true;
        var ended = await FrameAsync(reader);
        Assert.Equal("Ended", ended.Kind);
        Assert.Equal("TargetUnavailable", ended.Reason);
        await Assert.Single(provider.Sessions).Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false, "InstanceReplaced")]
    [InlineData(true, "TargetUnavailable")]
    public async Task Upstream_eof_rechecks_ownership_and_transport_before_reporting_completion(
        bool outage,
        string reason)
    {
        var deployment = await SeedAsync();
        provider.Block = false;
        provider.AtEof = () =>
        {
            if (outage)
                provider.Outage = true;
            else
                provider.Replaced = true;
        };
        using var response = await Client.GetAsync(Url(deployment));
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<RuntimeLogFrame>(line, Json)!)
            .ToArray();
        Assert.Equal("Ended", lines[^1].Kind);
        Assert.Equal(reason, lines[^1].Reason);
        Assert.True(Assert.Single(provider.Sessions).Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task A_stalled_periodic_native_check_reports_timeout_and_cancels_output_before_the_lifetime_limit()
    {
        var deployment = await SeedAsync();
        using var response = await Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
            HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await FrameAsync(reader);
        await FrameAsync(reader);
        var session = Assert.Single(provider.Sessions);
        await session.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.StalledVerification = true;
        var ended = await FrameAsync(reader);
        Assert.Equal("Ended", ended.Kind);
        Assert.Equal("Timeout", ended.Reason);
        await session.ReadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Output_is_unicode_safe_bounded_and_lifetime_is_finite_even_without_more_output()
    {
        var deployment = await SeedAsync();
        provider.Block = false;
        provider.Output = string.Concat(Enumerable.Repeat("🙂", 2000));
        using (var response = await Client.GetAsync(Url(deployment)))
        {
            var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<RuntimeLogFrame>(line, Json)!)
                .ToArray();
            Assert.Equal("OutputLimit", lines[^1].Reason);
            Assert.Equal(4096, lines[^1].OutputBytes);
            Assert.DoesNotContain(
                '\uFFFD',
                string.Concat(lines.Where(frame => frame.Kind == "Output").Select(frame => frame.Text)));
        }

        provider.Block = true;
        provider.Output = "controlled-runtime-marker\n";
        using var finite = await Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, Url(deployment)),
            HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await finite.Content.ReadAsStreamAsync());
        await FrameAsync(reader);
        await FrameAsync(reader);
        Assert.Equal("LifetimeLimit", (await FrameAsync(reader)).Reason);
        await provider.Sessions.Last().Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Target_outage_is_safe_and_reconnect_opens_a_new_window()
    {
        var deployment = await SeedAsync();
        provider.Outage = true;
        using var unavailable = await Client.GetAsync(Url(deployment));
        Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        Assert.Equal(
            "TargetUnavailable",
            (await unavailable.Content.ReadFromJsonAsync<RuntimeLogsUnavailable>())!.Reason);
        Assert.DoesNotContain("private-outage-canary", await unavailable.Content.ReadAsStringAsync());
        provider.Outage = false;
        provider.Block = false;
        using var response = await Client.GetAsync(Url(deployment));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class TestProvider : IResourceDeploymentObserver, IResourceDeploymentDiagnosticsProvider
    {
        public ConcurrentQueue<TrackedStream> Sessions { get; } = new();
        public bool Replaced { get; set; }
        public bool Outage { get; set; }
        public bool Block { get; set; } = true;
        public TimeSpan CloseDelay { get; set; }
        public Action? AtEof { get; set; }
        public bool StalledVerification { get; set; }
        public string Output { get; set; } = "controlled-runtime-marker\n";

        public Task<WorkloadDiagnostics> DiscoverAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkloadDiagnostics>(new AvailableWorkloadDiagnostics([], false, [], false, null));

        public Task<RuntimeLogOpenResult> OpenLogsAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            RuntimeLogSelection selection,
            CancellationToken cancellationToken = default)
        {
            if (Outage)
                throw new HttpRequestException("private-outage-canary");
            if (selection.InstanceUid != "owned-uid")
                return Task.FromResult<RuntimeLogOpenResult>(new UnavailableRuntimeLog("InstanceRemoved"));
            if (selection.Container != "app")
                return Task.FromResult<RuntimeLogOpenResult>(new UnavailableRuntimeLog("ContainerUnavailable"));
            var stream = new TrackedStream(Output, Block, AtEof, CloseDelay);
            Sessions.Enqueue(stream);
            return Task.FromResult<RuntimeLogOpenResult>(
                new OpenRuntimeLog(
                    new RuntimeLogSource(
                        stream,
                        async ct =>
                        {
                            if (Outage)
                                throw new HttpRequestException("private-outage-canary");
                            if (StalledVerification)
                                await Task.Delay(Timeout.Infinite, ct);
                            return Replaced ? "InstanceReplaced" : null;
                        })));
        }

        public Task<WorkloadObservation> ObserveAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkloadObservation>(new UnavailableWorkloadObservation("Unsupported"));
    }

    private sealed class TrackedStream(
        string output,
        bool block,
        Action? atEof,
        TimeSpan closeDelay
    ) : MemoryStream(Encoding.UTF8.GetBytes(output))
    {
        public TaskCompletionSource ReadBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (Position < Length || !block)
            {
                var count = await base.ReadAsync(buffer, cancellationToken);
                if (count == 0)
                    atEof?.Invoke();
                return count;
            }

            try
            {
                var pendingRead = Task.Delay(Timeout.Infinite, cancellationToken);
                ReadBlocked.TrySetResult();
                await pendingRead;
                return 0;
            }
            catch (OperationCanceledException)
            {
                ReadCanceled.TrySetResult();
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            Thread.Sleep(closeDelay);
            base.Dispose(disposing);
            Disposed.TrySetResult();
        }
    }
}
