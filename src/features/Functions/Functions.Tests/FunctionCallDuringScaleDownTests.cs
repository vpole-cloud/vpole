// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using k8s.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Runtime.Gateway;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Metering;
using Pole.Features.Functions.Runtime.Scaling;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <summary>
///     HTTP calls that arrive while the scaler stops a revision or while it starts again. Gateway, activation, scaler
///     and coordinator are real; only Kubernetes and the pods are not.
/// </summary>
public sealed partial class FunctionCallDuringScaleDownTests(
    FunctionCoordinatorSilo silo
) : IClassFixture<FunctionCoordinatorSilo>
{
    private static readonly TimeSpan LongEnoughToAnswer = TimeSpan.FromMilliseconds(600);

    [Fact]
    public async Task Calls_after_a_written_scale_to_zero_share_one_new_pod()
    {
        var function = new Function(silo.Client);
        await function.LookAsync();
        Assert.Equal([0], function.Cluster.Written);

        Task<Answer>[] calls = [function.CallAsync(), function.CallAsync(), function.CallAsync()];
        await AssertWaitsAsync(calls);
        // The old pod still looks ready.
        await function.LookAsync();
        await AssertWaitsAsync(calls);

        function.Cluster.RemoveStoppingPods();
        await function.LookAsync();

        Assert.All(await Task.WhenAll(calls), answer => Assert.Equal(AnswerOf("pod-2"), answer));
        Assert.Equal(1, function.Cluster.Desired);
        Assert.Equal(2, function.Cluster.StartedPods);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 3)]
    public async Task Call_before_the_write_cancels_the_scale_down(int minInstances, int pods)
    {
        var function = new Function(silo.Client, minInstances, pods);
        Answer? answer = null;
        function.WhenAnnounced(async () => answer = await function.CallAsync());

        await function.LookAsync();

        Assert.NotNull(answer);
        Assert.Equal(200, answer.Status);
        Assert.Empty(function.Cluster.Written);

        // Only this scale down is cancelled, not the next one.
        await function.LookAsync();
        Assert.Equal([minInstances], function.Cluster.Written);
    }

    [Fact]
    public async Task Call_waits_while_the_write_is_on_its_way()
    {
        var function = new Function(silo.Client);
        var writing = new TaskCompletionSource();
        var arrived = new TaskCompletionSource();
        function.Cluster.Writing = () =>
        {
            arrived.TrySetResult();
            return writing.Task;
        };
        var look = function.LookAsync();
        await arrived.Task;

        var call = function.CallAsync();
        await AssertWaitsAsync(call);

        writing.SetResult();
        await look;
        function.Cluster.RemoveStoppingPods();
        await function.LookAsync();

        Assert.Equal(AnswerOf("pod-2"), await call);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Call_waits_while_the_result_of_the_write_is_unknown(bool written)
    {
        var function = new Function(silo.Client);
        function.Cluster.DisconnectAtNextWrite(writeArrives: written);
        await function.LookAsync();

        var call = function.CallAsync();
        await function.LookAsync();
        await AssertWaitsAsync(call);

        function.Cluster.Reconnect();
        await function.LookAsync();
        function.Cluster.RemoveStoppingPods();
        await function.LookAsync();

        Assert.Equal(AnswerOf("pod-2"), await call);
    }

    [Fact]
    public async Task Call_after_a_refused_write_cancels_the_scale_down()
    {
        var function = new Function(silo.Client);
        var key = new FunctionRevisionCoordinationKey(
            function.Target.App.TenantId,
            function.Target.App.Id,
            function.Target.Revision.Id);
        var owner = (await silo.Client.TryAcquireOwnershipAsync(
            key,
            new FunctionScalerOwnershipRequest("scaler", "server"))).Token!;
        var stop = (await silo.Client.BeginQuiescingAsync(
            key,
            new FunctionQuiescingBeginRequest("stop", owner, 0, 1, TimeSpan.Zero, IsServing: true))).Lease!;
        var write = (await silo.Client.BeginScaleAsync(
            key,
            new FunctionScaleBeginRequest("zero", owner, 0, stop.Epoch, 1, 0))).Lease!;
        await silo.Client.CompleteScaleAsync(
            key,
            new FunctionScaleCompleteRequest(
                write.IntentId,
                write.Generation,
                FunctionCoordinationCompletionOutcome.Failed,
                owner));

        Assert.Equal(AnswerOf("pod-1"), await function.CallAsync());
    }

    [Fact]
    public async Task Call_during_a_scale_down_to_the_minimum_uses_a_pod_that_stays()
    {
        var function = new Function(silo.Client, minInstances: 1, pods: 3);
        await function.LookAsync();

        var call = function.CallAsync();
        await AssertWaitsAsync(call);
        function.Cluster.RemoveStoppingPods();
        await function.LookAsync();

        Assert.Equal(AnswerOf("pod-1"), await call);
        Assert.Equal([1], function.Cluster.Written);
    }

    [Fact]
    public async Task Scale_down_that_does_not_end_in_time_is_the_reason_in_the_answer()
    {
        var function = new Function(silo.Client, timeoutSeconds: 1);
        await function.LookAsync();

        var answer = await function.CallAsync();

        Assert.Equal(503, answer.Status);
        Assert.Contains("\"revision_scaling\"", answer.Body, StringComparison.Ordinal);
        Assert.NotNull(answer.RetryAfter);
    }

    [Fact]
    public async Task Wait_for_the_scale_down_and_for_the_new_pod_share_one_limit()
    {
        var clock = new ShiftedClock();
        var function = new Function(silo.Client, timeoutSeconds: 30, gatewayClock: clock);
        await function.LookAsync();
        function.Cluster.StartsPods = false;

        var call = function.CallAsync();
        await AssertWaitsAsync(call);
        clock.StopwatchShift = TimeSpan.FromSeconds(25);
        function.Cluster.RemoveStoppingPods();
        await function.LookAsync();

        // About 5 seconds are left. A limit of its own would give the new pod 30.
        var answer = await call.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(503, answer.Status);
        Assert.Contains("\"activation_failed\"", answer.Body, StringComparison.Ordinal);
    }

    /// <remarks>
    ///     The old write can still arrive. Only a newer write of the activation makes Kubernetes refuse it, so without that
    ///     it could stop the pod under the call.
    /// </remarks>
    [Fact]
    public async Task Call_that_cancels_a_scale_down_is_protected_from_an_older_write_with_an_unknown_result()
    {
        var clock = new ShiftedClock();
        var ownSilo = new FunctionCoordinatorSilo(clock, recoveryGraceSeconds: 0);
        await ownSilo.InitializeAsync();
        try
        {
            var coordinator = ownSilo.Client;
            var key = new FunctionRevisionCoordinationKey("tenant", "app", "revision");
            var (owner, stop) = await AnnounceAsync("first");
            var write = await coordinator.BeginScaleAsync(
                key,
                new FunctionScaleBeginRequest("zero", owner, 0, stop.Epoch, 1, 0));
            Assert.Equal(FunctionScaleBeginDecisionKind.Granted, write.Kind);

            clock.DateShift = TimeSpan.FromSeconds(new FunctionCoordinationOptions().ScaleTransitionLeaseSeconds + 1);
            await AnnounceAsync("second");
            var call = await coordinator.AcquireAsync(
                key,
                new FunctionAdmissionRequest("call", "call", "webhook", FunctionAdmissionTriggerKind.Http, 0));

            Assert.Equal(FunctionAdmissionDecisionKind.Granted, call.Kind);
            Assert.True(call.RequiresActivationFence);

            async Task<(FunctionScalerOwnershipToken Owner, FunctionQuiescingLease Stop)> AnnounceAsync(string name)
            {
                var ownership = await coordinator.TryAcquireOwnershipAsync(
                    key,
                    new FunctionScalerOwnershipRequest(name, "server"));
                var token = Assert.IsType<FunctionScalerOwnershipToken>(ownership.Token);
                var announced = await coordinator.BeginQuiescingAsync(
                    key,
                    new FunctionQuiescingBeginRequest(name, token, 0, 1, TimeSpan.Zero, IsServing: true));
                return (token, Assert.IsType<FunctionQuiescingLease>(announced.Lease));
            }
        }
        finally
        {
            await ownSilo.DisposeAsync();
        }
    }

    [Fact]
    public async Task Late_call_does_not_keep_a_revision_that_was_replaced_during_the_scale_down()
    {
        var function = new Function(silo.Client);
        Answer? answer = null;
        function.WhenAnnounced(async () =>
        {
            // Only the drain limit can stop it at the next look.
            function.Replace(DateTimeOffset.UtcNow.AddDays(-30), scaleDownDelaySeconds: 3600);
            answer = await function.CallAsync();
        });
        await function.LookAsync();
        Assert.Equal(AnswerOf("pod-1"), answer);

        await function.LookAsync();

        Assert.Equal([0], function.Cluster.Written);
    }

    [Fact]
    public async Task Call_during_the_scale_down_of_a_replaced_revision_is_refused_at_once()
    {
        var function = new Function(silo.Client);
        function.Replace(DateTimeOffset.UtcNow, scaleDownDelaySeconds: 0);
        await function.LookAsync();

        var answer = await function.CallAsync();

        Assert.Equal(503, answer.Status);
        Assert.Contains("\"revision_scaling\"", answer.Body, StringComparison.Ordinal);
        Assert.Equal([0], function.Cluster.Written);
    }

    private static Answer AnswerOf(string pod) => new(200, pod, null);

    private static async Task AssertWaitsAsync(params Task<Answer>[] calls)
    {
        var first = await Task.WhenAny([.. calls, Task.Delay(LongEnoughToAnswer)]);
        Assert.False(first is Task<Answer>, first is Task<Answer> answered ? $"Answered: {await answered}" : "");
    }

    private sealed record Answer(
        int Status,
        string Body,
        string? RetryAfter
    );

    private sealed class Function
    {
        private readonly FunctionHttpGateway gateway;
        private readonly FunctionScaler scaler;

        public Function(
            FunctionCoordinationClient coordinator,
            int minInstances = 0,
            int pods = 1,
            int timeoutSeconds = 30,
            TimeProvider? gatewayClock = null)
        {
            Cluster = new FakeCluster(pods);
            Target = CreateTarget(new FunctionScalingPolicy(minInstances, 5, 4, 8, 0, timeoutSeconds));
            Targets = new FakeTargetSource(Target);
            var options = new FunctionGatewayOptions();
            var placements = new FixedPlacementResolver();
            var agent = Agent = new FakeAgentClient(Cluster);
            PendingCalls = new FunctionPendingAdmissionLimiter(options);
            scaler = new FunctionScaler(
                Targets,
                Cluster,
                agent,
                coordinator,
                placements,
                Cluster,
                new FunctionScalerOptions(),
                options,
                TimeProvider.System,
                NullLogger<FunctionScaler>.Instance);
            gateway = new FunctionHttpGateway(
                new FixedRouteResolver(
                    new ResolvedFunctionHttpRoute(
                        Target.App,
                        Target.Revision,
                        new FunctionHttpRouteBinding(
                            "trigger-1",
                            "webhook",
                            "orders",
                            ["POST"],
                            FunctionExposure.Internal))),
                Cluster,
                new FunctionEndpointSelector(TimeProvider.System),
                placements,
                new FunctionRevisionActivator(Cluster, coordinator, Cluster, TimeProvider.System),
                agent,
                PendingCalls,
                new FunctionPublicRateLimiter(options, TimeProvider.System),
                coordinator,
                coordinator,
                new NoMeterWriter(),
                options,
                gatewayClock ?? TimeProvider.System);
            Options = options;
        }

        public FakeCluster Cluster { get; }
        public FakeTargetSource Targets { get; }
        public FunctionScaleTarget Target { get; }
        public FakeAgentClient Agent { get; }
        public FunctionPendingAdmissionLimiter PendingCalls { get; }
        public FunctionGatewayOptions Options { get; }

        /// <summary>The delay is zero, so a look at an idle revision begins to scale it down.</summary>
        public Task LookAsync() => scaler.RunOnceAsync(CancellationToken.None);

        /// <summary>Runs once after the scaler has announced the scale down and before it writes.</summary>
        public void WhenAnnounced(Func<Task> action)
        {
            var reads = 0;
            // The scaler reads the Deployment for its look and again behind the announcement.
            Cluster.Reading = () => ++reads == 2 ? action() : Task.CompletedTask;
        }

        /// <summary>From here on the scaler sees a revision that no longer serves.</summary>
        public void Replace(DateTimeOffset replacedAtUtc, int scaleDownDelaySeconds) => Targets.Target = Target with
        {
            IsServing = false,
            Revision = Target.Revision with
            {
                Status = new DrainingFunctionRevisionStatus(replacedAtUtc.AddHours(-1), replacedAtUtc),
                Spec = Target.Revision.Spec with
                {
                    Scaling = Target.Revision.Spec.Scaling with { ScaleDownDelaySeconds = scaleDownDelaySeconds },
                },
            },
        };

        public Task InvokeAsync(HttpContext context) => gateway.InvokeAsync(
            context,
            "orders",
            "orders",
            context.RequestAborted);

        public async Task<Answer> CallAsync()
        {
            var context = new DefaultHttpContext();
            context.Connection.LocalPort = Options.InternalPort;
            context.Request.Method = "POST";
            context.Request.ContentLength = 0;
            var body = new MemoryStream();
            context.Response.Body = body;
            await InvokeAsync(context);
            return new Answer(
                context.Response.StatusCode,
                Encoding.UTF8.GetString(body.ToArray()),
                context.Response.Headers.RetryAfter);
        }

        private static FunctionScaleTarget CreateTarget(FunctionScalingPolicy scaling)
        {
            var spec = new FunctionRevisionSpecInput(
                new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
                PoleFunctionProtocol.Version,
                new FunctionConfiguration(
                    ImmutableDictionary<string, string>.Empty,
                    ImmutableDictionary<string, FunctionSecretReference>.Empty),
                new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
                scaling,
                [
                    new FunctionHandlerSpec(
                        "webhook",
                        8,
                        new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Internal)),
                ],
                InternetAccess: false);
            var created = FunctionAppFactory.Create(
                "tenant-1",
                "group-1",
                new FunctionPlacementIdentity(
                    "507f1f77bcf86cd799439091",
                    "507f1f77bcf86cd799439092",
                    "507f1f77bcf86cd799439093"),
                "orders",
                "orders",
                spec,
                [],
                DateTimeOffset.UtcNow);
            // The coordinators of all tests live in one silo, and an app has one rate limit.
            var revision = created.Revision with
            {
                Id = Guid.NewGuid().ToString("N")[..24],
                FunctionAppId = Guid.NewGuid().ToString("N")[..24],
                Status = new ActiveFunctionRevisionStatus(DateTimeOffset.UtcNow),
            };
            var app = created.FunctionApp with
            {
                Id = revision.FunctionAppId,
                ActiveRevisionId = revision.Id,
                PendingRevisionId = null,
                Status = FunctionAppStatus.Ready,
            };
            return new FunctionScaleTarget(app, revision, true, new Dictionary<string, int>(StringComparer.Ordinal));
        }
    }

    /// <summary>The real clock, moved forward. Its timers do not jump.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        /// <summary>Moves the measured durations, but not the leases, which compare dates with another clock.</summary>
        public TimeSpan StopwatchShift { get; set; }

        public TimeSpan DateShift { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + DateShift;

        public override long GetTimestamp() => (System.GetElapsedTime(0) + StopwatchShift).Ticks;
    }

    /// <summary>One Deployment. Its stopping pods look ready until the test removes them.</summary>
    private sealed class FakeCluster : IFunctionRevisionKubernetesManager, IFunctionEndpointRegistry
    {
        private static readonly FunctionRevisionKubernetesUnavailable NoAnswer = new("No answer.");
        private readonly object sync = new();
        private bool connected = true;
        private int desired;
        private long generation;
        private bool? lastWriteArrives;
        private int podNumber;
        private ImmutableArray<FunctionEndpoint> pods = [];

        public FakeCluster(int pods)
        {
            desired = pods;
            StartPods(pods);
        }

        public List<int> Written { get; } = [];
        public int Desired => desired;
        public int StartedPods => podNumber;
        public bool StartsPods { get; set; } = true;
        public Func<Task> Reading { get; set; } = () => Task.CompletedTask;
        public Func<Task> Writing { get; set; } = () => Task.CompletedTask;

        /// <summary>The next write gets no answer, and neither does anything after it.</summary>
        public void DisconnectAtNextWrite(bool writeArrives) => lastWriteArrives = writeArrives;

        public void Reconnect() => connected = true;

        public async Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default)
        {
            if (!connected)
                return new FunctionRevisionKubernetesOperationError(NoAnswer);
            await Reading();
            lock (sync)
                return new FunctionReplicaState(
                    desired,
                    pods.Length,
                    pods.Length,
                    pods.Length,
                    GenerationObserved: true,
                    generation);
        }

        public async Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default)
        {
            await Writing();
            if (lastWriteArrives is not { } arrives)
            {
                Write(replicas, coordinationGeneration);
                return new FunctionRevisionKubernetesMutationCompleted();
            }

            lastWriteArrives = null;
            connected = false;
            if (arrives)
                Write(replicas, coordinationGeneration);
            return new FunctionRevisionKubernetesOperationError(NoAnswer);
        }

        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service)
        {
            lock (sync)
                return new FunctionEndpointSnapshot(service, pods, DateTimeOffset.UtcNow);
        }

        public void RemoveStoppingPods()
        {
            lock (sync)
                pods = [.. pods.Take(desired)];
        }

        /// <summary>The pods of an earlier write become ready.</summary>
        public void StartWrittenPods()
        {
            lock (sync)
                StartPods(desired - pods.Length);
        }

        private void Write(int replicas, long coordinationGeneration)
        {
            lock (sync)
            {
                Written.Add(replicas);
                generation = coordinationGeneration;
                desired = replicas;
                if (StartsPods)
                    StartPods(replicas - pods.Length);
            }
        }

        private void StartPods(int count)
        {
            for (var pod = 0; pod < count; pod++)
            {
                podNumber++;
                pods = pods.Add(new FunctionEndpoint($"10.0.0.{podNumber}", 8080, $"pod-{podNumber}"));
            }
        }

        public Task<string?> ReadStartProblemAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> UpdateNetworkPolicyWaitAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();
    }

    /// <summary>Every pod is idle and answers a call with its own name.</summary>
    private sealed class FakeAgentClient(
        FakeCluster cluster
    ) : IFunctionAgentClient
    {
        public ConcurrentQueue<byte[]?> ReceivedBodies { get; } = [];

        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => Ok(
            HttpStatusCode.OK,
            new FunctionAgentStatusResponse(
                PoleFunctionProtocol.Version,
                endpoint.TargetUid!,
                FunctionAgentLifecycleState.Accepting,
                new FunctionCapacityStatus(8, 0, 0, 8),
                [new FunctionHandlerCapacityStatus("webhook", new FunctionCapacityStatus(8, 0, 0, 8))],
                [],
                false,
                DateTimeOffset.UtcNow));

        public Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> ReserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            ReserveFunctionAttemptRequest request,
            CancellationToken cancellationToken) => Ok(
            HttpStatusCode.OK,
            new ReserveFunctionAttemptResponse(
                request.Attempt.AttemptId,
                "reservation",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddSeconds(5),
                false));

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken)
        {
            ReceivedBodies.Enqueue(((HttpFunctionInvocationPayload)request.Payload).Body);
            return Ok(
                HttpStatusCode.Accepted,
                new StartFunctionAttemptResponse(
                    attemptId,
                    DateTimeOffset.UtcNow,
                    false,
                    PoleFunctionProtocol.AttemptStatusPath(attemptId)));
        }

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken) => Ok(
            HttpStatusCode.OK,
            new FunctionAttemptStatusResponse(
                endpoint.TargetUid!,
                DateTimeOffset.UtcNow,
                new CompletedFunctionAttemptStatus(
                    attemptId,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    FunctionAttemptOutcome.Succeeded,
                    new HttpFunctionInvocationResult(200, [], Encoding.UTF8.GetBytes(endpoint.TargetUid!)),
                    null)));

        private static Task<FunctionAgentProtocolResponse<T>> Ok<T>(HttpStatusCode status, T value) =>
            Task.FromResult(new FunctionAgentProtocolResponse<T>(status, value, null));
    }

    private sealed class FakeTargetSource(
        FunctionScaleTarget target
    ) : IFunctionScaleTargetSource
    {
        public FunctionScaleTarget Target { get; set; } = target;

        public Task<IReadOnlyList<FunctionScaleTarget>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FunctionScaleTarget>>([Target]);

        public Task<FunctionRevisionLifecycleOutcome> MarkRetiredAsync(
            FunctionScaleTarget retired,
            CancellationToken cancellationToken) =>
            Task.FromResult<FunctionRevisionLifecycleOutcome>(new FunctionRevisionLifecycleCompleted());
    }

    private sealed class FixedRouteResolver(
        ResolvedFunctionHttpRoute route
    ) : IFunctionRuntimeRouteResolver
    {
        public Task<FunctionRuntimeRouteResolution> ResolveAsync(
            string functionRoute,
            string handlerPath,
            string method,
            FunctionExposure exposure,
            CancellationToken cancellationToken = default) => Task.FromResult<FunctionRuntimeRouteResolution>(route);
    }

    private sealed class FixedPlacementResolver : IFunctionResourcePlacementResolver
    {
        public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => Task.FromResult<FunctionResourcePlacementOutcome>(
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "pole-tenant-rg",
                "507f1f77bcf86cd799439044",
                DeploymentPlacements.Compute));
    }

    private sealed class NoMeterWriter : IFunctionMeterWriter
    {
        public Task WriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task TryWriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
