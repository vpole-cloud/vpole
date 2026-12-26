// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Core.Internal;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Scaling;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <summary>
///     The Orleans state of a revision is lost or older than its Deployment, which stands at generation 12. The real
///     coordinator, activator, scaler and Kubernetes manager run against a Deployment in memory.
/// </summary>
public sealed partial class FunctionRevisionKubernetesManagerScaleFenceTests(
    FunctionRevisionKubernetesManagerScaleFenceTests.Silo silo
) : IClassFixture<FunctionRevisionKubernetesManagerScaleFenceTests.Silo>
{
    private const long Lost = 12;

    [Theory]
    [InlineData("empty state")]
    [InlineData("older state")]
    [InlineData("a refused start is open")]
    [InlineData("a refused scale-up is open")]
    public async Task First_start_after_a_loss_wakes_a_sleeping_revision(string state)
    {
        using var api = new Api(replicas: 0);
        var owner = await OwnerAsync(api, olderState: state == "older state");
        // An earlier version began these without looking at the Deployment.
        if (state == "a refused start is open")
            await owner.BeginStartAsync(observed: 0);
        if (state == "a refused scale-up is open")
            await owner.BeginScaleUpAsync(observed: 0);

        await StartAsync(api, owner);

        Assert.Equal(1, api.Replicas);
        Assert.True(api.Generation > Lost);
        Assert.Null((await owner.SnapshotAsync()).ActivationIntent);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task First_scale_after_a_loss_is_applied(bool up, bool olderState)
    {
        using var api = new Api(replicas: up ? 0 : 1);
        if (!up)
            api.ReplaceRevision();
        var owner = await OwnerAsync(api, olderState);
        using var scaler = CreateScaler(api, up);

        await scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal(up ? 1 : 0, api.Replicas);
        Assert.True(api.Generation > Lost);
        Assert.Null((await owner.SnapshotAsync()).PendingScaleIntent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_stop_of_the_old_owner_does_not_end_a_new_start(bool stopArrivesFirst)
    {
        using var api = new Api(replicas: 0);
        var old = await OldOwnerAsync(api);
        var owner = await OwnerAsync(api);
        var stop = await old.BeginStopAsync(Lost);
        Assert.Equal(Lost + 2, stop.Generation);
        var start = await owner.BeginStartAsync(Lost);

        if (stopArrivesFirst)
            Assert.True(await api.WriteAsync(stop));
        Assert.True(await api.WriteAsync(start));
        if (!stopArrivesFirst)
            Assert.False(await api.WriteAsync(stop));

        Assert.Equal(1, api.Replicas);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_loses_against_a_start_that_it_did_not_see(bool stopArrivesFirst)
    {
        using var api = new Api(replicas: 0);
        var old = await OldOwnerAsync(api);
        var owner = await OwnerAsync(api);
        // A pod runs, so the new owner has something to stop.
        var stop = await owner.BeginStopAsync(Lost, observedReplicas: 1);
        var start = await old.BeginStartAsync(Lost);

        Assert.True(await api.WriteAsync(stopArrivesFirst ? stop : start));
        Assert.False(await api.WriteAsync(stopArrivesFirst ? start : stop));

        Assert.Equal(stopArrivesFirst ? 0 : 1, api.Replicas);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Start_after_a_caught_up_stop_survives_a_late_stop_of_the_old_owner(
        bool closingAdmissionsHidesTheLoss,
        bool coordinatorReloads)
    {
        using var api = new Api(replicas: 1);
        var old = await OldOwnerAsync(api);
        // One below the Deployment: the number that closing admissions takes already reaches it.
        var owner = closingAdmissionsHidesTheLoss
            ? await OwnerAsync(api, startedCycles: (int)Lost - 1)
            : await OwnerAsync(api);
        await old.AbortStopAsync(Lost);
        var lateStop = await old.BeginStopAsync(Lost, observedReplicas: 1);
        Assert.Equal(Lost + 4, lateStop.Generation);
        await owner.StopAsync(api);
        Assert.Equal((0, Lost + 1), (api.Replicas, api.Generation));
        if (coordinatorReloads)
            await owner.ReloadAsync();

        await StartAsync(api, owner);
        Assert.Equal(1, api.Replicas);

        Assert.False(await api.WriteAsync(lateStop));
        Assert.Equal(1, api.Replicas);
    }

    [Fact]
    public async Task Old_owner_that_decides_again_continues_from_the_new_one()
    {
        using var api = new Api(replicas: 0);
        var old = await OldOwnerAsync(api);
        var owner = await OwnerAsync(api);
        await StartAsync(api, owner);
        var written = api.Generation;

        await old.StopAsync(api);

        Assert.Equal((0, written + 1), (api.Replicas, api.Generation));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(12)]
    public async Task Old_observation_changes_neither_the_number_nor_an_open_operation(long observed)
    {
        using var api = new Api(replicas: 0);
        var owner = await OldOwnerAsync(api);

        var start = await owner.BeginStartAsync(observed, observedReplicas: 4);
        var joined = await owner.BeginStartAsync(observed, observedReplicas: 4);

        Assert.Equal((Lost + 1, 1), (start.Generation, start.Replicas));
        Assert.Equal(start, joined);
        await owner.CompleteStartAsync(start);

        var scale = await owner.BeginScaleUpAsync(observed);
        var repeated = await owner.BeginScaleUpAsync(observed);

        Assert.Equal(Lost + 2, scale.Generation);
        Assert.Equal(scale, repeated);
    }

    [Fact]
    public async Task Second_request_joins_the_open_start_after_a_loss()
    {
        using var api = new Api(replicas: 0);
        var owner = await OwnerAsync(api);

        var first = await owner.BeginStartAsync(Lost);
        var beforeTheWrite = await owner.BeginStartAsync(Lost);
        Assert.True(await api.WriteAsync(first));
        var afterTheWrite = await owner.BeginStartAsync(api.Generation, api.Replicas);

        Assert.Equal(first, beforeTheWrite);
        Assert.Equal(first, afterTheWrite);
        Assert.True(await api.WriteAsync(afterTheWrite));
        Assert.Single(api.Handler.PutRequests);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(9, 5)]
    public async Task Start_after_a_loss_never_reduces_the_replicas_below_the_maximum(int running, int expected)
    {
        using var api = new Api(running);

        await StartAsync(api, await OwnerAsync(api));

        Assert.Equal(expected, api.Replicas);
    }

    [Fact]
    public async Task Start_after_an_aborted_stop_that_hid_the_loss_keeps_the_running_pods()
    {
        using var api = new Api(replicas: 3, generation: 2);
        var owner = await OwnerAsync(api);
        await owner.AbortStopAsync(observed: 2, observedReplicas: 3);
        Assert.Equal(api.Generation, (await owner.SnapshotAsync()).Generation);

        await StartAsync(api, owner);

        Assert.Equal(3, api.Replicas);
    }

    [Fact]
    public async Task Stop_that_ended_after_closing_admissions_is_continued_and_not_taken_for_applied()
    {
        using var api = new Api(replicas: 1);
        api.ReplaceRevision();
        var owner = await OwnerAsync(api);
        // The older state remembers a stop, but a pod has been started since.
        using var earlier = new Api(replicas: 1, generation: 0);
        await owner.StopAsync(earlier);
        await owner.CloseAdmissionsAsync(Lost, observedReplicas: 1);
        await owner.ReleaseAsync();
        using var scaler = CreateScaler(api, isServing: false);

        await scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal((0, Lost + 1), (api.Replicas, api.Generation));
    }

    [Theory]
    [InlineData(long.MaxValue - 5)]
    [InlineData(long.MaxValue)]
    public async Task Number_without_room_for_the_step_is_refused(long generation)
    {
        using var api = new Api(replicas: 0, generation);
        var owner = await OwnerAsync(api);

        var result = await StartAsync(api, owner);

        var error = Assert.IsType<FunctionRevisionActivationError>(result.Value);
        Assert.Contains(
            "scale generation",
            Assert.IsType<FunctionActivationCoordinatorRejected>(error.Value).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FunctionScaleBeginDecisionKind.Rejected, (await owner.TryScaleAsync(2, 0, generation)).Kind);
        Assert.Equal(FunctionScaleBeginDecisionKind.Rejected, (await owner.TryScaleAsync(0, 1, generation)).Kind);
        Assert.Equal(FunctionQuiescingDecisionKind.Rejected, (await owner.TryCloseAdmissionsAsync(generation, 1)).Kind);
        Assert.Empty(api.Handler.PutRequests);
        Assert.Equal(0, (await owner.SnapshotAsync()).Generation);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("twelve", false)]
    [InlineData("-12", false)]
    public async Task Start_needs_a_readable_number_or_none(string? annotation, bool started)
    {
        using var api = new Api(replicas: 0);
        if (annotation is null)
            api.Deployment.Metadata.Annotations.Remove(FunctionRevisionInKubernetes.ScaleGenerationAnnotation);
        else
            api.Deployment.Metadata.Annotations[FunctionRevisionInKubernetes.ScaleGenerationAnnotation] = annotation;

        await StartAsync(api, await OwnerAsync(api));

        Assert.Equal(started ? 1 : 0, api.Replicas);
        Assert.Equal(started ? 1 : 0, api.Handler.PutRequests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task Start_that_cannot_read_the_deployment_opens_no_operation(HttpStatusCode status, bool temporary)
    {
        using var api = new Api(replicas: 0, getFailure: status);
        var owner = await OwnerAsync(api);

        var result = await StartAsync(api, owner);

        var error = Assert.IsType<FunctionRevisionActivationError>(result.Value);
        Assert.Equal(temporary, Assert.IsType<FunctionActivationScaleRejected>(error.Value).Error.IsTemporary());
        Assert.Null((await owner.SnapshotAsync()).ActivationIntent);
    }

    private FunctionScaler CreateScaler(Api api, bool isServing)
    {
        var target = new FunctionScaleTarget(
            api.Subject.App,
            api.Subject.Revision,
            isServing,
            isServing ? new Dictionary<string, int> { ["webhook"] = 1 } : new Dictionary<string, int>());
        return new FunctionScaler(
            new SingleTarget(target),
            new FunctionEndpointRegistry(TimeProvider.System),
            agentClient: null!,
            silo.Client,
            new ReadyPlacement(api.Subject.Placement),
            api.Manager,
            new FunctionScalerOptions(),
            new FunctionGatewayOptions(),
            TimeProvider.System,
            NullLogger<FunctionScaler>.Instance);
    }

    private async Task<FunctionRevisionActivationOutcome> StartAsync(Api api, Owner owner)
    {
        Assert.Equal(Owner.KeyOf(api.Subject), owner.Key);
        return await new FunctionRevisionActivator(
            new FunctionEndpointRegistry(TimeProvider.System),
            silo.Client,
            api.Manager,
            TimeProvider.System).EnsureActiveAsync(api.Subject);
    }

    /// <summary>The coordinator that serves the revision now.</summary>
    private async Task<Owner> OwnerAsync(
        Api api,
        bool olderState = false,
        int startedCycles = 0)
    {
        var owner = new Owner(silo, Owner.KeyOf(api.Subject));
        await owner.CountToAsync(olderState ? 3 : startedCycles);
        return owner;
    }

    /// <summary>The coordinator that wrote the number on the Deployment. It has the same revision, but its own state.</summary>
    private async Task<Owner> OldOwnerAsync(Api api)
    {
        var owner = new Owner(silo, Owner.KeyOf(api.Subject) with { TenantId = "old-owner" });
        await owner.CountToAsync(Lost);
        return owner;
    }

    private sealed record Lease(
        string Id,
        long Generation,
        int Replicas
    );

    private sealed class Owner(
        Silo silo,
        FunctionRevisionCoordinationKey key
    )
    {
        private FunctionQuiescingLease? quiescing;
        private FunctionScalerOwnershipToken? token;

        public FunctionRevisionCoordinationKey Key { get; } = key;

        public static FunctionRevisionCoordinationKey KeyOf(FunctionRevisionInKubernetes subject) => new(
            subject.App.TenantId,
            subject.App.Id,
            subject.Revision.Id);

        public Task<FunctionRevisionCoordinatorSnapshot> SnapshotAsync() => silo.Client.GetSnapshotAsync(Key);

        /// <summary>Raises the number like finished operations do.</summary>
        public async Task CountToAsync(long generation)
        {
            for (var next = 1; next <= generation; next++)
            {
                var start = await BeginStartAsync(observed: 0);
                Assert.Equal(next, start.Generation);
                await silo.Client.CompleteActivationAsync(
                    Key,
                    new FunctionActivationCompleteRequest(
                        start.Id,
                        start.Generation,
                        FunctionCoordinationCompletionOutcome.Failed));
            }
        }

        public async Task<Lease> BeginStartAsync(long observed, int observedReplicas = 0)
        {
            var decision = await silo.Client.BeginActivationAsync(
                Key,
                new FunctionActivationBeginRequest(Guid.NewGuid().ToString("N"), 1, observed, observedReplicas));
            var lease = Assert.IsType<FunctionActivationLease>(decision.Lease);
            return new Lease(lease.LeaseId, lease.Generation, lease.DesiredReplicas);
        }

        public async Task CompleteStartAsync(Lease start) => Assert.Equal(
            FunctionActivationCompleteDecision.Completed,
            await silo.Client.CompleteActivationAsync(
                Key,
                new FunctionActivationCompleteRequest(
                    start.Id,
                    start.Generation,
                    FunctionCoordinationCompletionOutcome.Applied)));

        public async Task<Lease> BeginScaleUpAsync(long observed)
        {
            var lease = Assert.IsType<FunctionScaleLease>((await TryScaleAsync(2, 0, observed)).Lease);
            return new Lease(lease.IntentId, lease.Generation, lease.DesiredReplicas);
        }

        public async Task<FunctionScaleBeginDecision> TryScaleAsync(
            int replicas,
            int observedReplicas,
            long observed) => await silo.Client.BeginScaleAsync(
            Key,
            new FunctionScaleBeginRequest(
                $"scale-to-{replicas}",
                await TokenAsync(),
                replicas,
                QuiescingEpoch: null,
                observedReplicas,
                observed));

        public async Task<Lease> BeginStopAsync(long observed, int observedReplicas = 1)
        {
            await CloseAdmissionsAsync(observed, observedReplicas);
            var decision = await silo.Client.BeginScaleAsync(
                Key,
                new FunctionScaleBeginRequest(
                    "stop",
                    await TokenAsync(),
                    0,
                    quiescing!.Epoch,
                    observedReplicas,
                    observed));
            var lease = Assert.IsType<FunctionScaleLease>(decision.Lease);
            return new Lease(lease.IntentId, lease.Generation, lease.DesiredReplicas);
        }

        public async Task AbortStopAsync(long observed, int observedReplicas = 1)
        {
            await CloseAdmissionsAsync(observed, observedReplicas);
            await OpenAdmissionsAsync(FunctionQuiescingCompletionOutcome.Aborted);
        }

        public async Task CloseAdmissionsAsync(long observed, int observedReplicas) => quiescing
            = Assert.IsType<FunctionQuiescingLease>((await TryCloseAdmissionsAsync(observed, observedReplicas)).Lease);

        public async Task<FunctionQuiescingDecision> TryCloseAdmissionsAsync(long observed, int observedReplicas) =>
            await silo.Client.BeginQuiescingAsync(
                Key,
                new FunctionQuiescingBeginRequest(
                    Guid.NewGuid().ToString("N"),
                    await TokenAsync(),
                    observed,
                    observedReplicas));

        /// <summary>Lets the real scaler own the revision.</summary>
        public async Task ReleaseAsync()
        {
            await silo.Client.ReleaseOwnershipAsync(Key, await TokenAsync());
            token = null;
        }

        public async Task StopAsync(Api api)
        {
            var stop = await BeginStopAsync(api.Generation, api.Replicas);
            Assert.True(await api.WriteAsync(stop));
            Assert.Equal(
                FunctionScaleCompleteDecision.Completed,
                await silo.Client.CompleteScaleAsync(
                    Key,
                    new FunctionScaleCompleteRequest(
                        stop.Id,
                        stop.Generation,
                        FunctionCoordinationCompletionOutcome.Applied,
                        await TokenAsync())));
            await OpenAdmissionsAsync(FunctionQuiescingCompletionOutcome.Converged);
        }

        /// <summary>Unloads the coordinator, so that only its stored state remains.</summary>
        public async Task ReloadAsync()
        {
            var before = (await SnapshotAsync()).CoordinatorIncarnation;
            await silo.Grain(Key).Cast<IGrainManagementExtension>().DeactivateOnIdle();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await SnapshotAsync()).CoordinatorIncarnation == before)
                await Task.Delay(20, timeout.Token);
            token = null;
        }

        private async Task OpenAdmissionsAsync(FunctionQuiescingCompletionOutcome outcome) => Assert.Equal(
            FunctionQuiescingCompleteDecision.Completed,
            await silo.Client.CompleteQuiescingAsync(
                Key,
                new FunctionQuiescingCompleteRequest(
                    await TokenAsync(),
                    quiescing!.LeaseId,
                    quiescing.Epoch,
                    outcome)));

        private async Task<FunctionScalerOwnershipToken> TokenAsync() => token
            ??= Assert.IsType<FunctionScalerOwnershipToken>(
                (await silo.Client.TryAcquireOwnershipAsync(
                    Key,
                    new FunctionScalerOwnershipRequest("test-scaler", "test"))).Token);
    }

    private sealed class Api : IDisposable
    {
        private readonly Kubernetes kubernetes;

        public Api(
            int replicas,
            long generation = Lost,
            HttpStatusCode? getFailure = null)
        {
            var subject = CreateSubject();
            // Every test has its own revision, and with it its own coordinator in the shared silo.
            Subject = subject with
            {
                Revision = subject.Revision with
                {
                    Id = Guid.NewGuid().ToString("N")[..24],
                    Spec = subject.Revision.Spec with
                    {
                        // No pod becomes ready here.
                        Scaling = subject.Revision.Spec.Scaling with { ActivationTimeoutSeconds = 1 },
                    },
                },
            };
            Deployment = Deployment(Subject, replicas, generation);
            Handler = new DeploymentHandler(Deployment) { KeepsWrites = true, GetFailureStatus = getFailure };
            kubernetes = CreateKubernetes(Handler);
            Manager = CreateManager(kubernetes);
        }

        public V1Deployment Deployment { get; }
        public DeploymentHandler Handler { get; }
        public FunctionRevisionKubernetesManager Manager { get; }
        public FunctionRevisionInKubernetes Subject { get; private set; }
        public int Replicas => Deployment.Spec.Replicas ?? 0;

        public long Generation =>
            long.Parse(
                Deployment.Metadata.Annotations[FunctionRevisionInKubernetes.ScaleGenerationAnnotation],
                CultureInfo.InvariantCulture);

        public void Dispose()
        {
            kubernetes.Dispose();
            Handler.Dispose();
        }

        /// <summary>Another revision serves for long enough that the scaler stops this one without asking its pods.</summary>
        public void ReplaceRevision() => Subject = Subject with
        {
            Revision = Subject.Revision with
            {
                Status = new DrainingFunctionRevisionStatus(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            },
        };

        public async Task<bool> WriteAsync(Lease lease) =>
            await Manager.ScaleAsync(Subject, lease.Replicas, lease.Generation) is
                FunctionRevisionKubernetesMutationCompleted;
    }

    private sealed class SingleTarget(
        FunctionScaleTarget target
    ) : IFunctionScaleTargetSource
    {
        public Task<IReadOnlyList<FunctionScaleTarget>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FunctionScaleTarget>>([target]);

        public Task<FunctionRevisionLifecycleOutcome> MarkRetiredAsync(
            FunctionScaleTarget retired,
            CancellationToken cancellationToken) =>
            Task.FromResult<FunctionRevisionLifecycleOutcome>(new FunctionRevisionLifecycleCompleted());
    }

    private sealed class ReadyPlacement(
        FunctionResourcePlacement placement
    ) : IFunctionResourcePlacementResolver
    {
        public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionResourcePlacementOutcome>(placement);
    }

    public sealed class Silo : IAsyncLifetime
    {
        // Without the grace period a coordinator may stop a revision right after it was loaded.
        private readonly FunctionCoordinationOptions options = new() { RecoveryGraceSeconds = 0 };
        private IHost? host;

        public FunctionCoordinationClient Client => new(Grains, options, TimeProvider.System);

        private IGrainFactory Grains => host!.Services.GetRequiredService<IGrainFactory>();

        public async Task InitializeAsync()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.UseOrleans(silo => silo
                .UseLocalhostClustering(FreePort(), FreePort())
                .AddMemoryGrainStorage(FunctionCoordinationStorage.ProviderName));
            builder.Services.AddSingleton(new FunctionGatewayOptions());
            builder.Services.AddSingleton(options);
            host = builder.Build();
            await host.StartAsync();
        }

        public async Task DisposeAsync()
        {
            if (host is null)
                return;
            await host.StopAsync();
            host.Dispose();
        }

        public IFunctionRevisionCoordinatorGrain Grain(FunctionRevisionCoordinationKey key) =>
            Grains.GetGrain<IFunctionRevisionCoordinatorGrain>(key.ToGrainKey());

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
