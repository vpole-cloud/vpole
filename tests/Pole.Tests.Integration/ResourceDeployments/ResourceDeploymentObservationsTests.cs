// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using k8s.Autorest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>
///     One read that observes several deployments: which of them it answers for, that each answers for itself, and that
///     all batches together leave places of the shared read budget free.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ResourceDeploymentObservationsTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/resource-deployments/observations";
    private static readonly ResourceTypeId Type = ResourceTypeId.Create("pole/health-test");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly TestResourceGroupAccess groupAccess = new();

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    [Fact]
    public async Task Answers_only_for_visible_deployments_and_names_no_target()
    {
        var visible = await SeedAsync(Data.TenantId);
        var hidden = await SeedAsync(Data.TenantId);
        var foreign = await SeedAsync(ObjectId.GenerateNewId().ToString(), visible.ResourceGroupId);
        groupAccess.Select(Data.TenantId, visible.ResourceGroupId);

        var body = await ReadAsync(
            HttpStatusCode.OK,
            visible.Id.ToUpperInvariant(),
            visible.Id,
            hidden.Id,
            foreign.Id,
            ObjectId.GenerateNewId().ToString());

        using var document = JsonDocument.Parse(body);
        var item = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(visible.Id, item.GetProperty("deploymentId").GetString());
        Assert.Equal("Unsupported", item.GetProperty("observation").GetProperty("reason").GetString());
        Assert.DoesNotContain("target", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(visible.ResolvedPlacement.DeploymentTargetId, body);
        Assert.DoesNotContain(visible.ResolvedPlacement.KubernetesNamespace, body);

        Assert.Equal("[]", await ReadAsync(HttpStatusCode.OK, hidden.Id));
        groupAccess.Select(Data.TenantId);
        Assert.Contains("permission-required", await ReadAsync(HttpStatusCode.Forbidden, visible.Id));
    }

    [Fact]
    public async Task Accepts_from_one_to_fifty_valid_ids()
    {
        await ReadAsync(HttpStatusCode.BadRequest);
        await ReadAsync(HttpStatusCode.BadRequest, "not-an-id");
        await ReadAsync(HttpStatusCode.OK, Ids(50));
        await ReadAsync(HttpStatusCode.BadRequest, Ids(51));

        static string[] Ids(int count) =>
            Enumerable.Range(0, count).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
    }

    [Fact]
    public async Task A_slow_a_refused_and_a_missing_deployment_leave_the_others()
    {
        var (slow, refused, missing) = (await SeedAsync(), await SeedAsync(), await SeedAsync());
        var (ready, last) = (await SeedAsync(), await SeedAsync());
        using var harness = new Harness(Persistence());
        harness.Read = async (deployment, ct) =>
        {
            if (deployment.Id == slow.Id || deployment.Id == last.Id)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (deployment.Id == refused.Id)
                throw Native(HttpStatusCode.Forbidden);
            return deployment.Id == missing.Id ? throw Native(HttpStatusCode.NotFound) : Ready;
        };

        var batch = harness.Batch.InvokeAsync([slow, refused, missing, ready, last], CancellationToken.None);
        // The slow one keeps its place, so the last one starts only after the answers of the three between them.
        await harness.StartedAsync(5);
        Assert.False(batch.IsCompleted);
        harness.Clock.Advance(ObserveResourceDeployments.ItemTimeout);
        var answers = await batch.WaitAsync(Wait);

        Assert.Equal(
            [slow.Id, refused.Id, missing.Id, ready.Id, last.Id],
            answers.Select(answer => answer.DeploymentId));
        Assert.Equal(["Timeout", "Forbidden", "NotFound"], answers.Take(3).Select(Reason));
        Assert.True(Assert.IsType<ObservedWorkload>(answers[3].Observation).Ready);
        Assert.Equal("Timeout", Reason(answers[4]));
    }

    [Fact]
    public async Task All_batches_together_hold_two_places_and_leave_two_for_other_reads()
    {
        var deployments = new List<ResourceDeployment>();
        for (var index = 0; index < 6; index++)
            deployments.Add(await SeedAsync());
        using var harness = new Harness(Persistence());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Read = async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Ready;
        };

        var first = harness.Batch.InvokeAsync(deployments[..3], CancellationToken.None);
        var second = harness.Batch.InvokeAsync(deployments[3..], CancellationToken.None);
        await harness.StartedAsync(2);
        // Two other reads start while the batches hold their places and still wait for more.
        using var otherStarted = new SemaphoreSlim(0);
        var others = Enumerable.Range(0, 2)
            .Select(_ => harness.Budget.ReadAsync(async ct =>
            {
                otherStarted.Release();
                await release.Task.WaitAsync(ct);
                return harness.Active;
            }))
            .ToArray();
        for (var index = 0; index < others.Length; index++)
            Assert.True(await otherStarted.WaitAsync(Wait), "Another read found no free place.");
        Assert.Equal(2, harness.Active);
        Assert.Equal(2, harness.Started);

        release.SetResult();
        var answers = (await first.WaitAsync(Wait)).Concat(await second.WaitAsync(Wait)).ToArray();
        await Task.WhenAll(others).WaitAsync(Wait);
        Assert.Equal(6, answers.Length);
        Assert.All(answers, answer => Assert.IsType<ObservedWorkload>(answer.Observation));
        Assert.Equal(2, harness.MostActive);
    }

    [Fact]
    public async Task A_batch_ends_after_ten_seconds_and_answers_for_what_it_did_not_read()
    {
        var deployments = new List<ResourceDeployment>();
        for (var index = 0; index < 6; index++)
            deployments.Add(await SeedAsync());
        using var harness = new Harness(Persistence());
        harness.Read = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Ready;
        };

        var batch = harness.Batch.InvokeAsync(deployments, CancellationToken.None);
        await harness.StartedAsync(2);
        harness.Clock.Advance(ObserveResourceDeployments.ItemTimeout);
        await harness.StartedAsync(4);
        harness.Clock.Advance(ObserveResourceDeployments.BatchTimeout - ObserveResourceDeployments.ItemTimeout);
        var answers = await batch.WaitAsync(Wait);

        Assert.All(answers, answer => Assert.Equal("Timeout", Reason(answer)));
        Assert.Equal(6, answers.Count);
        Assert.Equal(4, harness.Started);
    }

    [Fact]
    public async Task With_time_for_only_some_the_first_ones_of_the_request_are_answered()
    {
        var seeded = new List<ResourceDeployment>();
        for (var index = 0; index < 6; index++)
            seeded.Add(await SeedAsync());
        var requested = seeded.Select(deployment => deployment.Id).OrderDescending(StringComparer.Ordinal).ToArray();
        groupAccess.Select(Data.TenantId, seeded.Select(deployment => deployment.ResourceGroupId).ToArray());
        using var harness = new Harness(Persistence());
        harness.Read = async (deployment, ct) =>
        {
            if (!requested.Take(2).Contains(deployment.Id))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Ready;
        };

        var deployments = await Persistence()
            .LoadVisibleAsync(
                TenantReadScope.AllGroups(Data.TenantId),
                [.. requested, requested[0]],
                CancellationToken.None);
        var batch = harness.Batch.InvokeAsync(deployments, CancellationToken.None);
        await harness.StartedAsync(4);
        harness.Clock.Advance(ObserveResourceDeployments.BatchTimeout);
        var answers = await batch.WaitAsync(Wait);

        Assert.Equal(requested, answers.Select(answer => answer.DeploymentId));
        Assert.All(answers.Take(2), answer => Assert.IsType<ObservedWorkload>(answer.Observation));
        Assert.All(answers.Skip(2), answer => Assert.Equal("Timeout", Reason(answer)));

        // The endpoint keeps the same order.
        using var body = JsonDocument.Parse(await ReadAsync(HttpStatusCode.OK, requested));
        Assert.Equal(
            requested,
            body.RootElement.EnumerateArray().Select(item => item.GetProperty("deploymentId").GetString()));
    }

    [Fact]
    public async Task An_unexpected_error_of_one_deployment_leaves_the_others()
    {
        var (broken, ready) = (await SeedAsync(), await SeedAsync());
        using var harness = new Harness(Persistence());
        harness.Read = (deployment, _) => deployment.Id == broken.Id
            ? throw new JsonException("native object")
            : Task.FromResult(Ready);

        var answers = await harness.Batch.InvokeAsync([broken, ready], CancellationToken.None).WaitAsync(Wait);

        Assert.Equal("ObservationFailed", Reason(answers[0]));
        Assert.IsType<ObservedWorkload>(answers[1].Observation);
        await Assert.ThrowsAsync<MongoException>(() => ReadWithAsync(new MongoException("database")));
        var unreachable = await Assert.ThrowsAsync<TimeoutException>(() =>
            ReadWithAsync(new TimeoutException("database")));
        Assert.Equal("database", unreachable.Message);

        Task ReadWithAsync(Exception exception)
        {
            harness.Read = (_, _) => throw exception;
            return harness.Batch.InvokeAsync([broken, ready], CancellationToken.None).WaitAsync(Wait);
        }
    }

    /// <summary>A read can answer the end of the request with another exception than a cancellation.</summary>
    [Fact]
    public async Task A_cancelled_request_ends_the_batch_also_when_a_read_fails_unexpectedly()
    {
        ResourceDeployment[] deployments = [await SeedAsync(), await SeedAsync(), await SeedAsync()];
        using var harness = new Harness(Persistence());
        using var caller = new CancellationTokenSource();
        harness.Read = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new JsonException("cut off");
        };

        var batch = harness.Batch.InvokeAsync(deployments, caller.Token);
        await harness.StartedAsync(2);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => batch.WaitAsync(Wait));
        Assert.True(batch.IsCompleted);
        Assert.Equal(2, harness.Started);
    }

    /// <summary>Two reads can run at once again only when both places came back.</summary>
    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    [InlineData("late")]
    public async Task Places_come_back_after_a_read_that_did_not_end_well(string end)
    {
        ResourceDeployment[] deployments = [await SeedAsync(), await SeedAsync()];
        using var harness = new Harness(Persistence());
        using var caller = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Read = async (_, ct) =>
        {
            // A late read does not react to its deadline.
            await (end == "late" ? release.Task : release.Task.WaitAsync(ct));
            return end == "failed" ? throw new InvalidOperationException("unexpected") : Ready;
        };

        var batch = harness.Batch.InvokeAsync(deployments, caller.Token);
        await harness.StartedAsync(2);
        switch (end)
        {
            case "cancelled":
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(Wait));
                break;
            case "failed":
                release.SetResult();
                Assert.All(await batch.WaitAsync(Wait), answer => Assert.Equal("ObservationFailed", Reason(answer)));
                break;
            default:
                harness.Clock.Advance(ObserveResourceDeployments.BatchTimeout);
                release.SetResult();
                Assert.All(await batch.WaitAsync(Wait), answer => Assert.Equal("Timeout", Reason(answer)));
                break;
        }

        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Read = async (_, ct) =>
        {
            await again.Task.WaitAsync(ct);
            return Ready;
        };
        var next = harness.Batch.InvokeAsync(deployments, CancellationToken.None);
        await harness.StartedAsync(4);
        Assert.Equal(2, harness.Active);
        again.SetResult();
        Assert.All(await next.WaitAsync(Wait), answer => Assert.IsType<ObservedWorkload>(answer.Observation));
    }

    [Fact]
    public async Task A_wait_for_a_place_that_is_cancelled_takes_none()
    {
        using var places = new ObservationBatchPlaces();
        using var caller = new CancellationTokenSource();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = Enumerable.Range(0, ObservationBatchPlaces.Count)
            .Select(_ => places.UseAsync(() => release.Task, CancellationToken.None))
            .ToArray();
        var started = false;
        var waiting = places.UseAsync(
            () =>
            {
                started = true;
                return Task.FromResult(0);
            },
            caller.Token);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        release.SetResult(1);
        await Task.WhenAll(held);

        Assert.False(started);
        // Every place is free again, and no more than there were.
        var next = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var reads = Enumerable.Range(0, ObservationBatchPlaces.Count + 1)
            .Select(_ => places.UseAsync(
                () =>
                {
                    Interlocked.Increment(ref entered);
                    return next.Task;
                },
                CancellationToken.None))
            .ToArray();
        Assert.Equal(ObservationBatchPlaces.Count, entered);
        next.SetResult(1);
        await Task.WhenAll(reads);
    }

    [Fact]
    public async Task The_single_observation_keeps_its_events_and_a_batch_does_not_ask_for_them()
    {
        var deployment = await SeedAsync();
        using var harness = new Harness(Persistence());

        var single = await harness.Single.InvokeAsync(deployment, CancellationToken.None);
        Assert.Equal(1, harness.ReadsWithEvents);
        var batch = Assert.Single(await harness.Batch.InvokeAsync([deployment], CancellationToken.None));

        Assert.Equal(1, harness.ReadsWithEvents);
        var observed = Assert.IsType<ObservedWorkload>(single.Observation);
        Assert.Equal("BackOff", Assert.Single(observed.Events).Reason);
        Assert.Null(observed.EventsUnavailableReason);
        var brief = Assert.IsType<ObservedWorkload>(batch.Observation);
        Assert.Empty(brief.Events);
        Assert.Equal(ObservedWorkload.EventsNotRequested, brief.EventsUnavailableReason);
    }

    [Fact]
    public async Task A_fresh_shared_snapshot_answers_without_a_place_and_without_its_events()
    {
        var deployment = await SeedAsync();
        using var harness = new Harness(Persistence(), shared: true);
        harness.Store.FreshSnapshot = new ResourceDeploymentSharedObservation(
            new ResourceDeploymentObservationContext(deployment.ToReconciliationSnapshot(), 1),
            "binding",
            1,
            7,
            DateTime.UnixEpoch,
            ReadyWithEvents,
            null);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = Enumerable.Range(0, ObservationBatchPlaces.Count)
            .Select(_ => harness.Places.UseAsync(() => release.Task, CancellationToken.None))
            .ToArray();

        var answer = Assert.Single(
            await harness.Batch.InvokeAsync([deployment], CancellationToken.None).WaitAsync(Wait));

        Assert.Equal(7, answer.ObservationVersion);
        Assert.Equal(DateTime.UnixEpoch, answer.CheckedAtUtc);
        Assert.Empty(Assert.IsType<ObservedWorkload>(answer.Observation).Events);
        Assert.Equal(0, harness.Started);
        release.SetResult(1);
        await Task.WhenAll(held);
    }

    private static ObservedWorkload ReadyWithEvents =>
        new(true, true, 1, 1, 1, 1, 1, false, [], [new ObservedWorkloadEvent("BackOff", 1, DateTime.UnixEpoch)], null);

    private static WorkloadObservation Ready => ReadyWithEvents.WithoutEvents();

    private static HttpOperationException Native(HttpStatusCode status) => new("native")
    {
        Response = new HttpResponseMessageWrapper(new HttpResponseMessage(status), ""),
    };

    private async Task<string> ReadAsync(HttpStatusCode expected, params string[] ids)
    {
        using var response
            = await Client.GetAsync($"{Route}?{string.Join('&', ids.Select(id => $"deploymentId={id}"))}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode} {body}");
        return body;
    }

    private Task<ResourceDeployment> SeedAsync(string? tenantId = null, string? resourceGroupId = null) =>
        Fixture.DbContext.InsertResourceDeploymentAsync(
            tenantId ?? Data.TenantId,
            Type,
            ObjectId.GenerateNewId().ToString(),
            resourceGroupId ?? ObjectId.GenerateNewId().ToString());

    private ResourceDeploymentOperationsPersistence Persistence() => new(
        Fixture.DbContext.ResourceDeployments,
        (_, _) => Task.FromResult<RegisteredResource?>(null),
        (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
            new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
        TimeProvider.System);

    private static string Reason(ResourceDeploymentObservationDto answer) =>
        Assert.IsType<UnavailableWorkloadObservation>(answer.Observation).Reason;

    /// <summary>One process: its clock, budget and places, with a provider that the test controls.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider services;
        private readonly SemaphoreSlim startedAgain = new(0);
        private int active;
        private int mostActive;
        private int readsWithEvents;
        private int started;

        public Harness(ResourceDeploymentOperationsPersistence persistence, bool shared = false)
        {
            services = new ServiceCollection().AddSingleton(new Observer(this)).BuildServiceProvider();
            Budget = new ObservationReadBudget(Clock);
            var catalog = new ResourceDeploymentObserverCatalog(
            [
                shared
                    ? ResourceDeploymentObserverDescriptor.Create<Observer, ChangeSource>(Type)
                    : ResourceDeploymentObserverDescriptor.Create<Observer>(Type),
            ]);
            Single = new ObserveResourceDeployment(
                catalog,
                services,
                Clock,
                new ResourceDeploymentSharedObservationReader(
                    Store,
                    new ResourceDeploymentObservationContextLoader(
                        persistence,
                        catalog,
                        (_, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target)),
                    new ResourceDeploymentObservationOptions { Enabled = shared }),
                Budget);
            Batch = new ObserveResourceDeployments(
                Single,
                Places,
                Clock,
                NullLogger<ObserveResourceDeployments>.Instance);
        }

        public Func<ResourceDeploymentReconciliationSnapshot, CancellationToken, Task<WorkloadObservation>> Read
        {
            get;
            set;
        } = (_, _) => Task.FromResult(Ready);

        public NativeWatchTestClock Clock { get; } = new();
        public ObservationTestStore Store { get; } = new();
        public ObservationReadBudget Budget { get; }
        public ObservationBatchPlaces Places { get; } = new();
        public ObserveResourceDeployment Single { get; }
        public ObserveResourceDeployments Batch { get; }
        public int Active => Volatile.Read(ref active);
        public int Started => Volatile.Read(ref started);
        public int MostActive => Volatile.Read(ref mostActive);
        public int ReadsWithEvents => Volatile.Read(ref readsWithEvents);

        private static DeploymentTargetLookupDto Target =>
            new(
                "target",
                "Target",
                "cluster",
                "kubeconfig",
                1,
                new DeploymentTargetWorkloadConfigurationLookupDto(
                    1,
                    null,
                    new DeploymentTargetNetworkSourcesDto(
                        ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
                    DeploymentTargetNetworkDestinationsDto.None),
                1,
                true,
                true,
                false,
                "Healthy",
                TechnicalName: "test-target",
                NetworkPolicy: DeploymentTargetNetworkPolicyDto.Unknown);

        public void Dispose()
        {
            services.Dispose();
            Budget.Dispose();
            Places.Dispose();
            startedAgain.Dispose();
        }

        public async Task StartedAsync(int count)
        {
            while (Started < count)
                Assert.True(await startedAgain.WaitAsync(Wait), "The expected reads did not start.");
        }

        private async Task<WorkloadObservation> RunAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken ct)
        {
            var now = Interlocked.Increment(ref active);
            for (var most = MostActive; now > most; most = MostActive)
                Interlocked.CompareExchange(ref mostActive, now, most);
            Interlocked.Increment(ref started);
            startedAgain.Release();
            try
            {
                return await Read(deployment, ct);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        private sealed class Observer(
            Harness harness
        ) : IResourceDeploymentObserver, IResourceDeploymentBoundObserver
        {
            public Task<WorkloadObservation> ObserveAsync(
                ResourceDeploymentReconciliationSnapshot deployment,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref harness.readsWithEvents);
                return Task.FromResult<WorkloadObservation>(ReadyWithEvents);
            }

            public Task<WorkloadObservation> ObserveWithoutEventsAsync(
                ResourceDeploymentReconciliationSnapshot deployment,
                CancellationToken cancellationToken = default) => harness.RunAsync(deployment, cancellationToken);

            public Task<ResourceDeploymentBoundObservation> ObserveBoundAsync(
                ResourceDeploymentObservationContext context,
                string bindingId,
                CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class ChangeSource : IResourceDeploymentObservationChangeSource
        {
            public IAsyncEnumerable<ResourceDeploymentObservationChange> WatchAsync(
                ResourceDeploymentObservationContext context,
                CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }
    }
}
