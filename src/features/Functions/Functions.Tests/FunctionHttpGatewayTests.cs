// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using k8s.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Functions.Application.Runtime.Gateway;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Metering;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionHttpGatewayTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Warm_request_uses_ready_snapshot_without_activation()
    {
        var fixture = new GatewayFixture();

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("ok", await ReadBodyAsync(context));
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Single(fixture.Agent.ReservedEndpoints);
        Assert.Single(fixture.Agent.ExecutedEndpoints);
        Assert.Single(fixture.Agent.ObservedEndpoints);
        Assert.Equal(
            [
                FunctionMeterEventPhase.Admitted,
                FunctionMeterEventPhase.Started,
                FunctionMeterEventPhase.Completed,
            ],
            fixture.Meter.Events.Select(meter => meter.Phase));
        Assert.All(fixture.Meter.Events, meter => Assert.Equal(FunctionMeterTriggerKind.Http, meter.TriggerKind));
    }

    [Theory]
    [InlineData(ResourceDeploymentStatus.Pending, StatusCodes.Status200OK)]
    [InlineData(ResourceDeploymentStatus.Reconciling, StatusCodes.Status200OK)]
    [InlineData(ResourceDeploymentStatus.Failed, StatusCodes.Status503ServiceUnavailable)]
    public async Task Request_is_served_while_the_deployment_reconciles_but_not_after_it_failed(
        ResourceDeploymentStatus status,
        int expectedStatusCode)
    {
        var fixture = new GatewayFixture(placementResolver: DeploymentPlacements.Resolver(status));

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(expectedStatusCode, context.Response.StatusCode);
        if (expectedStatusCode == StatusCodes.Status503ServiceUnavailable)
            Assert.Equal("function_placement_unavailable", await ReadErrorCodeAsync(context));
    }

    [Fact]
    public async Task Request_uses_a_running_pod_while_the_cluster_does_not_answer()
    {
        var fixture = new GatewayFixture(placementResolver: DeploymentPlacements.WithoutAnswer());

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Single(fixture.Agent.ExecutedEndpoints);
        Assert.Equal(0, fixture.Activator.Calls);
    }

    /// <remarks>With the fence, the pod that looks ready may be about to stop, and only a write could keep it.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Request_starts_no_pod_while_the_cluster_does_not_answer(bool hasReadyPod, bool requiresFence)
    {
        var fixture = new GatewayFixture(
            registrySnapshot: hasReadyPod ? null : GatewayFixture.Snapshot([]),
            admissionCoordinator: requiresFence ? FencedAdmission() : null,
            placementResolver: DeploymentPlacements.WithoutAnswer());

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("function_placement_unavailable", await ReadErrorCodeAsync(context));
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ExecutedEndpoints);
    }

    [Theory]
    [InlineData("PUT", "items/42", 8081, "GET, HEAD")]
    [InlineData("DELETE", "items/42", 8081, "GET, HEAD")]
    [InlineData("PUT", "items/special", 8081, "GET, HEAD, POST")]
    [InlineData("GET", "items/42", 8082, "DELETE")]
    [InlineData("GET", "missing", 8081, null)]
    [InlineData("GET", "admin", 8081, null)]
    [InlineData("PUT", "admin", 8081, null)]
    public async Task Wrong_method_lists_only_the_methods_of_this_listener_and_unknown_routes_stay_not_found(
        string method,
        string path,
        int port,
        string? allow)
    {
        var fixture = new GatewayFixture(
            routeResolver: RouteResolver(
                Route("items/{id}", FunctionExposure.Public, "GET", "HEAD"),
                Route("items/special", FunctionExposure.Public, "post"),
                Route("items/{id}", FunctionExposure.Internal, "DELETE"),
                Route("admin", FunctionExposure.Internal, "GET")));

        var context = fixture.CreateContext(method, port);
        await fixture.Gateway.InvokeAsync(context, "orders", path);

        Assert.Equal(
            allow is null ? StatusCodes.Status404NotFound : StatusCodes.Status405MethodNotAllowed,
            context.Response.StatusCode);
        Assert.Equal(allow, context.Response.Headers.Allow.SingleOrDefault());
        Assert.Equal(
            allow is null ? "function_route_not_found" : "function_method_not_allowed",
            await ReadErrorCodeAsync(context));
        Assert.Null(fixture.AdmissionCoordinator.LastAcquireRequest);
    }

    [Theory]
    [InlineData("/functions/orders/items/42", "GET, HEAD")]
    [InlineData("/functions/orders/missing", null)]
    public async Task Method_that_no_route_can_declare_gets_the_same_answer_as_any_wrong_method(
        string path,
        string? allow)
    {
        var fixture = new GatewayFixture(
            routeResolver: RouteResolver(Route("items/{id}", FunctionExposure.Public, "GET", "HEAD")));
        var context = fixture.CreateContext(HttpMethods.Trace);
        context.Request.Path = path;
        context.RequestServices = new ServiceCollection().AddSingleton<IFunctionHttpGateway>(fixture.Gateway)
            .BuildServiceProvider();

        await FunctionGatewayEndpointMapping.DispatchAsync(context);

        Assert.Equal(
            allow is null ? StatusCodes.Status404NotFound : StatusCodes.Status405MethodNotAllowed,
            context.Response.StatusCode);
        Assert.Equal(allow, context.Response.Headers.Allow.SingleOrDefault());
    }

    [Fact]
    public async Task Post_start_meter_stall_is_bounded_and_preserves_user_response()
    {
        var meter = new StallingPostStartMeterWriter();
        var options = GatewayFixture.CreateOptions();
        options.PostStartMeterWriteTimeoutMilliseconds = 10;
        var fixture = new GatewayFixture(options: options, meterWriter: meter);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("ok", await ReadBodyAsync(context));
        Assert.Equal(1, meter.RequiredWrites);
        Assert.Equal(2, meter.CancelledPostStartWrites);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-40, -40)]
    [InlineData(-40, 0)]
    [InlineData(400, 400)]
    [InlineData(0, 400)]
    public async Task Clock_of_the_pod_does_not_change_the_usage_of_a_request(
        int startIsAheadByDays,
        int endIsAheadByDays)
    {
        var clock = new MovingClock(Now);
        var fixture = new GatewayFixture(
            agent: CreateTimedAgent(clock, Now.AddDays(startIsAheadByDays), Now.AddDays(endIsAheadByDays)),
            timeProvider: clock);

        await fixture.Gateway.InvokeAsync(fixture.CreateContext(), "orders", "items/42");

        Assert.Equal(
            [
                (FunctionMeterEventPhase.Admitted, Now),
                (FunctionMeterEventPhase.Started, Now.AddSeconds(1)),
                (FunctionMeterEventPhase.Completed, Now.AddSeconds(3)),
            ],
            fixture.Meter.Events.Select(meter => (meter.Phase, meter.OccurredAtUtc)));
        Assert.InRange(fixture.Meter.Events[2].ExecutionDurationMilliseconds!.Value, 0, 3_000);
    }

    /// <remarks>The server sees the attempt for 3 seconds. No value means that the pod sends no time.</remarks>
    [Theory]
    [InlineData(0, 2, 2_000)]
    [InlineData(-7_200, -7_198, 2_000)]
    [InlineData(-40 * 86_400, 2, 3_000)]
    [InlineData(2, 0, 3_000)]
    [InlineData(null, 2, 3_000)]
    [InlineData(0, null, 3_000)]
    public async Task Execution_time_is_that_of_the_pod_but_never_longer_than_the_server_saw(
        int? startIsAheadBySeconds,
        int? endIsAheadBySeconds,
        long expectedMilliseconds)
    {
        var clock = new MovingClock(Now);
        var fixture = new GatewayFixture(
            agent: CreateTimedAgent(
                clock,
                startIsAheadBySeconds is { } start ? Now.AddSeconds(start) : default,
                endIsAheadBySeconds is { } end ? Now.AddSeconds(end) : default),
            timeProvider: clock);

        await fixture.Gateway.InvokeAsync(fixture.CreateContext(), "orders", "items/42");

        Assert.Equal(expectedMilliseconds, fixture.Meter.Events[2].ExecutionDurationMilliseconds);
    }

    [Fact]
    public async Task Repeated_status_of_an_attempt_records_its_start_once()
    {
        var clock = new MovingClock(Now);
        var observations = 0;
        var fixture = new GatewayFixture(
            agent: new RecordingAgentClient
            {
                ReserveHandler = (_, request) => ReservationAt(clock, request),
                ExecuteHandler = (
                    _, _,
                    _) => throw new HttpRequestException("The answer to Execute is lost."),
                ObserveHandler = (endpoint, attemptId) =>
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    return ++observations < 3
                        ? Status(endpoint, new StartedFunctionAttemptStatus(attemptId, Now.AddDays(observations)))
                        : Status(endpoint, Completed(attemptId, Now, Now));
                },
            },
            timeProvider: clock);

        await fixture.Gateway.InvokeAsync(fixture.CreateContext(), "orders", "items/42");

        Assert.Equal(
            [
                (FunctionMeterEventPhase.Admitted, Now),
                (FunctionMeterEventPhase.Started, Now.AddSeconds(1)),
                (FunctionMeterEventPhase.Completed, Now.AddSeconds(3)),
            ],
            fixture.Meter.Events.Select(meter => (meter.Phase, meter.OccurredAtUtc)));
    }

    [Fact]
    public async Task Cold_request_activates_revision_and_dispatches_to_activated_endpoint()
    {
        var coldEndpoint = new FunctionEndpoint("10.0.0.8", 8080, "pod-cold");
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([]),
            activationSnapshot: GatewayFixture.Snapshot([coldEndpoint]));

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, fixture.Activator.Calls);
        Assert.Equal(coldEndpoint, Assert.Single(fixture.Agent.ExecutedEndpoints));
    }

    /// <summary>Anybody can call a function, so the answer never says why it did not start.</summary>
    [Fact]
    public async Task Caller_never_sees_why_the_function_did_not_start()
    {
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([]),
            activationError: new FunctionActivationTimedOut("The deadline passed.", "ImagePullBackOff"));

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        var body = await ReadBodyAsync(context);
        Assert.Contains("The Function revision could not be activated.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("deadline", body, StringComparison.Ordinal);
        Assert.DoesNotContain("reason", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ImagePull", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Warm_request_forces_activation_fence_after_expired_scale_barrier_recovery()
    {
        var fixture = new GatewayFixture(admissionCoordinator: FencedAdmission());

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, fixture.Activator.Calls);
        Assert.True(fixture.Activator.LastForceScaleFence);
        Assert.Single(fixture.Agent.ExecutedEndpoints);
    }

    [Fact]
    public async Task Admission_rejection_returns_429_without_activation_or_agent_calls()
    {
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([]),
            admission: new RejectingAdmissionLimiter());

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal("pending_limit_exceeded", await ReadErrorCodeAsync(context));
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Distributed_public_traffic_rejection_returns_429_without_admission_or_activation()
    {
        var traffic = new FakeTrafficCoordinator((
            _, _,
            _) => Task.FromResult(
            new FunctionTrafficDecision(
                FunctionTrafficDecisionKind.Rejected,
                FunctionTrafficRejection.RateLimitExceeded,
                2500)));
        var fixture = new GatewayFixture(registrySnapshot: GatewayFixture.Snapshot([]), trafficCoordinator: traffic);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal("rate_limit_exceeded", await ReadErrorCodeAsync(context));
        Assert.Equal("3", context.Response.Headers.RetryAfter);
        Assert.Equal(1, traffic.Calls);
        Assert.Equal(0, fixture.AdmissionCoordinator.AcquireCalls);
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Distributed_coordination_unavailable_returns_503_without_activation()
    {
        var admissionCoordinator = new FakeAdmissionCoordinator((
            _, _,
            _) => throw new InvalidOperationException("Orleans is unavailable."));
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([]),
            admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("function_coordination_unavailable", await ReadErrorCodeAsync(context));
        Assert.Equal(1, admissionCoordinator.AcquireCalls);
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Distributed_revision_quiescing_returns_503_with_retry_after()
    {
        var admissionCoordinator = new FakeAdmissionCoordinator((
            _, _,
            _) => Task.FromResult(
            new FunctionAdmissionDecision(
                FunctionAdmissionDecisionKind.Rejected,
                null,
                FunctionAdmissionRejection.RevisionQuiescing,
                1500,
                false)));
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([]),
            admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("revision_scaling", await ReadErrorCodeAsync(context));
        Assert.Equal("2", context.Response.Headers.RetryAfter);
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Theory]
    [InlineData(FunctionAdmissionRejection.InvalidRequest)]
    [InlineData(FunctionAdmissionRejection.IdempotencyConflict)]
    public async Task Invalid_distributed_admission_rejection_returns_503(FunctionAdmissionRejection rejection)
    {
        var admissionCoordinator = new FakeAdmissionCoordinator((
            _, _,
            _) => Task.FromResult(
            new FunctionAdmissionDecision(FunctionAdmissionDecisionKind.Rejected, null, rejection, 0, false)));
        var fixture = new GatewayFixture(admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("function_coordination_rejected", await ReadErrorCodeAsync(context));
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Granted_distributed_admission_without_token_returns_503()
    {
        var admissionCoordinator = new FakeAdmissionCoordinator((
            _, _,
            _) => Task.FromResult(
            new FunctionAdmissionDecision(
                FunctionAdmissionDecisionKind.Granted,
                null,
                FunctionAdmissionRejection.None,
                0,
                false)));
        var fixture = new GatewayFixture(admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("function_coordination_rejected", await ReadErrorCodeAsync(context));
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Lost_admission_heartbeat_aborts_a_pending_body_upload()
    {
        var admissionCoordinator = new FakeAdmissionCoordinator(
            renew: (
                _, _,
                _) => Task.FromResult(
                new FunctionAdmissionRenewalDecision(FunctionAdmissionRenewalDecisionKind.Stale, null)),
            tokenLifetime: TimeSpan.FromSeconds(10));
        var fixture = new GatewayFixture(admissionCoordinator: admissionCoordinator);
        var context = fixture.CreateContext();
        context.Request.ContentLength = 1;
        context.Request.Body = new BlockingRequestBodyStream();

        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("function_coordination_lost", await ReadErrorCodeAsync(context));
        Assert.Equal(1, admissionCoordinator.RenewCalls);
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
        AssertExactAdmissionRelease(admissionCoordinator);
    }

    [Fact]
    public async Task Request_body_timeout_releases_admission_while_heartbeat_is_healthy()
    {
        var options = GatewayFixture.CreateOptions();
        options.RequestBodyTimeoutSeconds = 3;
        var admissionCoordinator = new FakeAdmissionCoordinator(
            renew: (
                _, request,
                _) => Task.FromResult(
                new FunctionAdmissionRenewalDecision(
                    FunctionAdmissionRenewalDecisionKind.Renewed,
                    request.Token with { ExpiresAtUtc = DateTimeOffset.MaxValue })),
            tokenLifetime: TimeSpan.FromSeconds(3));
        var fixture = new GatewayFixture(options: options, admissionCoordinator: admissionCoordinator);
        var context = fixture.CreateContext();
        context.Request.ContentLength = 1;
        context.Request.Body = new BlockingRequestBodyStream();

        var invocation = fixture.Gateway.InvokeAsync(context, "orders", "items/42");
        await admissionCoordinator.FirstRenewal.WaitAsync(TimeSpan.FromSeconds(2));
        await invocation;

        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
        Assert.Equal("request_body_timeout", await ReadErrorCodeAsync(context));
        Assert.Equal(1, admissionCoordinator.RenewCalls);
        Assert.Equal(0, fixture.Activator.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
        AssertExactAdmissionRelease(admissionCoordinator);
    }

    [Fact]
    public async Task Accepted_execute_releases_admissions_before_observe()
    {
        var admissionCoordinator = new FakeAdmissionCoordinator();
        var pendingAdmission = new TrackingAdmissionLimiter();
        var admissionsWereReleasedAtObserve = false;
        var agent = new RecordingAgentClient
        {
            ObserveStarted = () =>
                admissionsWereReleasedAtObserve
                    = admissionCoordinator.Releases.Count == 1 && pendingAdmission.ActiveLeases == 0,
        };
        var fixture = new GatewayFixture(
            agent: agent,
            admission: pendingAdmission,
            admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.True(admissionsWereReleasedAtObserve);
        Assert.Equal(0, pendingAdmission.ActiveLeases);
        AssertExactAdmissionRelease(admissionCoordinator);
    }

    [Fact]
    public async Task Capacity_rejection_before_start_reroutes_same_attempt_to_next_endpoint()
    {
        var first = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var second = new FunctionEndpoint("10.0.0.2", 8080, "pod-2");
        var agent = new RecordingAgentClient
        {
            ReserveHandler = (endpoint, request) => endpoint == first
                ? new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                    HttpStatusCode.TooManyRequests,
                    null,
                    new FunctionProtocolError(PoleFunctionProtocolErrors.CapacityExhausted, "full", true))
                : RecordingAgentClient.SuccessfulReservation(request),
        };
        var fixture = new GatewayFixture(registrySnapshot: GatewayFixture.Snapshot([first, second]), agent: agent);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal([first, second], agent.ReservedEndpoints);
        Assert.Equal(second, Assert.Single(agent.ExecutedEndpoints));
        Assert.Equal(second, Assert.Single(agent.ObservedEndpoints));
        Assert.Single(agent.ReserveRequests.Select(request => request.Attempt.AttemptId).Distinct());
    }

    [Fact]
    public async Task Ambiguous_execute_failure_observes_same_endpoint_without_rerouting()
    {
        var first = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var second = new FunctionEndpoint("10.0.0.2", 8080, "pod-2");
        var admissionCoordinator = new FakeAdmissionCoordinator();
        var pendingAdmission = new TrackingAdmissionLimiter();
        var admissionsWereReleasedAtObserve = false;
        var agent = new RecordingAgentClient
        {
            ExecuteHandler = (
                _, _,
                _) => throw new HttpRequestException("response was lost"),
            ObserveStarted = () =>
                admissionsWereReleasedAtObserve
                    = admissionCoordinator.Releases.Count == 1 && pendingAdmission.ActiveLeases == 0,
        };
        var fixture = new GatewayFixture(
            registrySnapshot: GatewayFixture.Snapshot([first, second]),
            agent: agent,
            admission: pendingAdmission,
            admissionCoordinator: admissionCoordinator);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(first, Assert.Single(agent.ReservedEndpoints));
        Assert.Equal(first, Assert.Single(agent.ExecutedEndpoints));
        Assert.Equal(first, Assert.Single(agent.ObservedEndpoints));
        Assert.True(admissionsWereReleasedAtObserve);
        Assert.Equal(0, pendingAdmission.ActiveLeases);
        AssertExactAdmissionRelease(admissionCoordinator);
    }

    [Fact]
    public async Task Handler_500_and_safe_headers_are_passed_through_while_hop_by_hop_headers_are_removed()
    {
        var agent = new RecordingAgentClient
        {
            CompletionResult = new HttpFunctionInvocationResult(
                StatusCodes.Status500InternalServerError,
                [
                    new FunctionHttpHeader("Connection", ["X-Private"]),
                    new FunctionHttpHeader("X-Private", ["secret"]),
                    new FunctionHttpHeader("Transfer-Encoding", ["chunked"]),
                    new FunctionHttpHeader("Content-Length", ["7"]),
                    new FunctionHttpHeader("X-Visible", ["yes"]),
                ],
                Encoding.UTF8.GetBytes("failure")),
        };
        var fixture = new GatewayFixture(agent: agent);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("failure", await ReadBodyAsync(context));
        Assert.Equal("yes", context.Response.Headers["X-Visible"]);
        Assert.False(context.Response.Headers.ContainsKey("Connection"));
        Assert.False(context.Response.Headers.ContainsKey("X-Private"));
        Assert.False(context.Response.Headers.ContainsKey("Transfer-Encoding"));
        Assert.False(context.Response.Headers.ContainsKey("Content-Length"));
    }

    [Theory]
    [InlineData("HEAD", StatusCodes.Status200OK)]
    [InlineData("GET", StatusCodes.Status204NoContent)]
    [InlineData("GET", StatusCodes.Status304NotModified)]
    public async Task Response_body_is_suppressed_when_http_semantics_forbid_it(string method, int statusCode)
    {
        var agent = new RecordingAgentClient
        {
            CompletionResult = new HttpFunctionInvocationResult(
                statusCode,
                [],
                Encoding.UTF8.GetBytes("must-not-be-written")),
        };
        var fixture = new GatewayFixture(agent: agent);

        var context = fixture.CreateContext(method);
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(statusCode, context.Response.StatusCode);
        Assert.Equal("", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task Oversized_handler_response_is_rejected_as_invalid_agent_output()
    {
        var options = GatewayFixture.CreateOptions();
        options.MaxResponseBodyBytes = 3;
        var agent = new RecordingAgentClient
        {
            CompletionResult = new HttpFunctionInvocationResult(
                StatusCodes.Status200OK,
                [],
                Encoding.UTF8.GetBytes("four")),
        };
        var fixture = new GatewayFixture(agent: agent, options: options);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.Equal("invalid_handler_response", await ReadErrorCodeAsync(context));
    }

    [Theory]
    [InlineData(8081, FunctionExposure.Public)]
    [InlineData(8082, FunctionExposure.Internal)]
    public async Task Listener_port_selects_public_or_internal_route_exposure(
        int port,
        FunctionExposure expectedExposure)
    {
        var fixture = new GatewayFixture();

        var context = fixture.CreateContext(localPort: port);
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(expectedExposure, fixture.Resolver.LastExposure);
    }

    [Fact]
    public async Task Control_listener_does_not_resolve_or_dispatch_function_routes()
    {
        var fixture = new GatewayFixture();

        var context = fixture.CreateContext(localPort: fixture.Options.ControlPort);
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Equal(0, fixture.Resolver.Calls);
        Assert.Empty(fixture.Agent.ReservedEndpoints);
    }

    [Fact]
    public async Task Only_allowlisted_non_sensitive_request_headers_reach_the_handler()
    {
        var options = GatewayFixture.CreateOptions();
        options.ForwardedRequestHeaders = new HashSet<string>(
            [
                "X-Allowed", "Authorization", "Cookie", "Host", "X-Pole-Tenant-ID",
                "X-Forwarded-For", "Connection", "X-Connection-Nominated",
            ],
            StringComparer.OrdinalIgnoreCase);
        var fixture = new GatewayFixture(options: options);
        var context = fixture.CreateContext();
        context.Request.Headers["X-Allowed"] = "visible";
        context.Request.Headers.Authorization = "Bearer user-token";
        context.Request.Headers.Cookie = "session=secret";
        context.Request.Host = new HostString("functions.example");
        context.Request.Headers["X-Pole-Tenant-ID"] = "another-tenant";
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        context.Request.Headers.Connection = "X-Connection-Nominated";
        context.Request.Headers["X-Connection-Nominated"] = "remove-me";

        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        var payload = Assert.IsType<HttpFunctionInvocationPayload>(fixture.Agent.ExecuteRequests.Single().Payload);
        var forwarded = payload.Headers.ToDictionary(header => header.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("visible", Assert.Single(forwarded["X-Allowed"].Values));
        Assert.DoesNotContain("Authorization", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Cookie", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-Pole-Tenant-ID", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-Forwarded-For", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Connection", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-Connection-Nominated", forwarded.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reservation_attempt_identity_mismatch_is_rejected_without_execution()
    {
        var agent = new RecordingAgentClient
        {
            ReserveHandler = (_, request) => RecordingAgentClient.SuccessfulReservation(request) with
            {
                Value = RecordingAgentClient.SuccessfulReservation(request).Value! with
                {
                    AttemptId = "different-attempt",
                },
            },
        };
        var fixture = new GatewayFixture(agent: agent);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.Equal("agent_attempt_mismatch", await ReadErrorCodeAsync(context));
        Assert.Empty(agent.ExecutedEndpoints);
    }

    [Fact]
    public async Task Observation_agent_identity_mismatch_is_rejected_without_rerouting()
    {
        var agent = new RecordingAgentClient
        {
            ObservedAgentInstanceId = "different-pod",
        };
        var fixture = new GatewayFixture(agent: agent);

        var context = fixture.CreateContext();
        await fixture.Gateway.InvokeAsync(context, "orders", "items/42");

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.Equal("agent_identity_mismatch", await ReadErrorCodeAsync(context));
        Assert.Single(agent.ReservedEndpoints);
        Assert.Single(agent.ExecutedEndpoints);
        Assert.Single(agent.ObservedEndpoints);
    }

    private static FakeAdmissionCoordinator FencedAdmission() => new((
        _, request,
        _) => Task.FromResult(
        new FunctionAdmissionDecision(
            FunctionAdmissionDecisionKind.Granted,
            new FunctionAdmissionToken(
                request.AdmissionId,
                "recovery-lease",
                "coordinator-incarnation",
                DateTimeOffset.MaxValue),
            FunctionAdmissionRejection.None,
            0,
            RequiresActivationFence: true)));

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    /// <summary>The real route resolver over an app with these routes.</summary>
    private static FunctionRuntimeRouteResolver RouteResolver(params FunctionHttpRouteBinding[] routes)
    {
        var resolved = GatewayFixture.CreateResolvedRoute();
        var binding = FunctionRouteBindingFactory.Reserve(resolved.App, Now) with
        {
            State = FunctionRouteBindingState.Active,
            ActiveRevisionId = resolved.Revision.Id,
            HttpRoutes = [.. routes],
        };
        return new FunctionRuntimeRouteResolver((_, _) => Task.FromResult<FunctionRuntimeRouteTarget?>(
            new FunctionRuntimeRouteTarget(resolved.App, resolved.Revision, binding)));
    }

    private static FunctionHttpRouteBinding Route(
        string route,
        FunctionExposure exposure,
        params string[] methods) => new(
        $"{exposure}-{route}",
        "webhook",
        route,
        methods.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
        exposure);

    private static async Task<string> ReadErrorCodeAsync(HttpContext context)
    {
        var json = await ReadBodyAsync(context);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("code").GetString()!;
    }

    private static void AssertExactAdmissionRelease(FakeAdmissionCoordinator coordinator)
    {
        Assert.NotNull(coordinator.LastAcquireRequest);
        Assert.NotNull(coordinator.LastGrantedToken);
        var acquired = coordinator.LastAcquireRequest;
        var granted = coordinator.LastGrantedToken;
        var release = Assert.Single(coordinator.Releases);
        Assert.Equal(acquired.AdmissionId, granted.AdmissionId);
        Assert.Equal(granted.AdmissionId, release.Request.AdmissionId);
        Assert.Equal(granted.LeaseId, release.Request.LeaseId);
        Assert.Equal(granted.CoordinatorIncarnation, release.Request.CoordinatorIncarnation);
        Assert.Equal("tenant-1", release.Key.TenantId);
        Assert.Equal("507f1f77bcf86cd799439011", release.Key.FunctionAppId);
        Assert.Equal("507f1f77bcf86cd799439012", release.Key.RevisionId);
    }

    /// <summary>An agent that needs 1 second to answer Execute and 2 more to end, and reports these times.</summary>
    private static RecordingAgentClient CreateTimedAgent(
        MovingClock clock,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc) => new()
    {
        ReserveHandler = (_, request) => ReservationAt(clock, request),
        ExecuteHandler = (
            _, attemptId,
            _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return new FunctionAgentProtocolResponse<StartFunctionAttemptResponse>(
                HttpStatusCode.Accepted,
                new StartFunctionAttemptResponse(
                    attemptId,
                    startedAtUtc,
                    false,
                    PoleFunctionProtocol.AttemptStatusPath(attemptId)),
                null);
        },
        ObserveHandler = (endpoint, attemptId) =>
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            return Status(endpoint, Completed(attemptId, startedAtUtc, completedAtUtc));
        },
    };

    private static FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse> ReservationAt(
        MovingClock clock,
        ReserveFunctionAttemptRequest request) => new(
        HttpStatusCode.OK,
        new ReserveFunctionAttemptResponse(
            request.Attempt.AttemptId,
            "reservation-token",
            clock.GetUtcNow(),
            clock.GetUtcNow().AddSeconds(5),
            false),
        null);

    private static FunctionAgentProtocolResponse<FunctionAttemptStatusResponse> Status(
        FunctionEndpoint endpoint,
        FunctionAttemptStatus status) => new(
        HttpStatusCode.OK,
        new FunctionAttemptStatusResponse(endpoint.TargetUid!, Now, status),
        null);

    private static CompletedFunctionAttemptStatus Completed(
        string attemptId,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc) => new(
        attemptId,
        startedAtUtc,
        completedAtUtc,
        FunctionAttemptOutcome.Succeeded,
        new HttpFunctionInvocationResult(StatusCodes.Status200OK, [], []),
        null);

    private sealed class MovingClock(
        DateTimeOffset now
    ) : TimeProvider
    {
        private DateTimeOffset utcNow = now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public override long GetTimestamp() => utcNow.UtcTicks;

        public void Advance(TimeSpan time) => utcNow += time;
    }

    private sealed class GatewayFixture
    {
        private static readonly FunctionEndpoint DefaultEndpoint = new("10.0.0.1", 8080, "pod-1");

        public GatewayFixture(
            FunctionEndpointSnapshot? registrySnapshot = null,
            FunctionEndpointSnapshot? activationSnapshot = null,
            FunctionRevisionActivationError? activationError = null,
            RecordingAgentClient? agent = null,
            IFunctionPendingAdmissionLimiter? admission = null,
            FunctionGatewayOptions? options = null,
            IFunctionMeterWriter? meterWriter = null,
            FakeAdmissionCoordinator? admissionCoordinator = null,
            FakeTrafficCoordinator? trafficCoordinator = null,
            IFunctionResourcePlacementResolver? placementResolver = null,
            IFunctionRuntimeRouteResolver? routeResolver = null,
            TimeProvider? timeProvider = null)
        {
            Options = options ?? CreateOptions();
            var resolved = CreateResolvedRoute();
            Resolver = new RecordingRouteResolver(resolved);
            Registry = new StubEndpointRegistry(registrySnapshot ?? Snapshot([DefaultEndpoint]));
            Activator = new RecordingActivator(activationSnapshot ?? Snapshot([DefaultEndpoint]), activationError);
            Agent = agent ?? new RecordingAgentClient();
            Meter = new RecordingMeterWriter();
            AdmissionCoordinator = admissionCoordinator ?? new FakeAdmissionCoordinator();
            TrafficCoordinator = trafficCoordinator ?? new FakeTrafficCoordinator();
            Gateway = new FunctionHttpGateway(
                routeResolver ?? Resolver,
                Registry,
                new SnapshotOrderEndpointSelector(),
                placementResolver ?? new FixedPlacementResolver(),
                Activator,
                Agent,
                admission ?? new FunctionPendingAdmissionLimiter(Options),
                new AllowingPublicRateLimiter(),
                AdmissionCoordinator,
                TrafficCoordinator,
                meterWriter ?? Meter,
                Options,
                timeProvider ?? TimeProvider.System);
        }

        public FunctionGatewayOptions Options { get; }
        public RecordingRouteResolver Resolver { get; }
        public StubEndpointRegistry Registry { get; }
        public RecordingActivator Activator { get; }
        public RecordingAgentClient Agent { get; }
        public RecordingMeterWriter Meter { get; }
        public FakeAdmissionCoordinator AdmissionCoordinator { get; }
        public FakeTrafficCoordinator TrafficCoordinator { get; }
        public FunctionHttpGateway Gateway { get; }

        public DefaultHttpContext CreateContext(string method = "POST", int? localPort = null)
        {
            var context = new DefaultHttpContext();
            context.Connection.LocalPort = localPort ?? Options.PublicPort;
            context.Request.Method = method;
            context.Request.Path = "/functions/orders/items/42";
            context.Request.QueryString = new QueryString("?expand=true");
            context.Request.ContentLength = 0;
            context.Response.Body = new MemoryStream();
            return context;
        }

        public static FunctionGatewayOptions CreateOptions() => new()
        {
            ControlPort = 8080,
            PublicPort = 8081,
            InternalPort = 8082,
            ExecutionTimeoutSeconds = 10,
            AgentLongPollMilliseconds = 100,
        };

        public static FunctionEndpointSnapshot Snapshot(IEnumerable<FunctionEndpoint> endpoints) => new(
            new FunctionServiceKey("507f1f77bcf86cd799439093", "pole-tenant-rg", "function-orders-agent"),
            endpoints.ToImmutableArray(),
            Now);

        public static ResolvedFunctionHttpRoute CreateResolvedRoute()
        {
            var spec = new FunctionRevisionSpecInput(
                new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
                PoleFunctionProtocol.Version,
                new FunctionConfiguration(
                    ImmutableDictionary<string, string>.Empty,
                    ImmutableDictionary<string, FunctionSecretReference>.Empty),
                new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
                new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
                [
                    new FunctionHandlerSpec(
                        "webhook",
                        4,
                        new HttpFunctionTriggerSpec(
                            "",
                            "items/{id}",
                            ["GET", "HEAD", "POST"],
                            FunctionExposure.Public)),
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
                Now);
            const string appId = "507f1f77bcf86cd799439011";
            const string revisionId = "507f1f77bcf86cd799439012";
            var app = created.FunctionApp with
            {
                Id = appId,
                ActiveRevisionId = revisionId,
                PendingRevisionId = null,
                Status = FunctionAppStatus.Ready,
            };
            var revision = (created.Revision with
                {
                    Id = revisionId,
                    FunctionAppId = appId,
                }).MarkReady(Now)
                .Activate();
            var route = new FunctionHttpRouteBinding(
                "trigger-1",
                "webhook",
                "items/{id}",
                ["GET", "HEAD", "POST"],
                FunctionExposure.Public);
            return new ResolvedFunctionHttpRoute(app, revision, route);
        }
    }

    private sealed class RecordingRouteResolver(
        ResolvedFunctionHttpRoute route
    ) : IFunctionRuntimeRouteResolver
    {
        public int Calls { get; private set; }
        public FunctionExposure? LastExposure { get; private set; }

        public Task<FunctionRuntimeRouteResolution> ResolveAsync(
            string functionRoute,
            string handlerPath,
            string method,
            FunctionExposure exposure,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastExposure = exposure;
            return Task.FromResult<FunctionRuntimeRouteResolution>(route);
        }
    }

    private sealed class StubEndpointRegistry(
        FunctionEndpointSnapshot snapshot
    ) : IFunctionEndpointRegistry
    {
        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service) => snapshot;

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();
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

    private sealed class SnapshotOrderEndpointSelector : IFunctionEndpointSelector
    {
        public IReadOnlyList<FunctionEndpoint> Order(FunctionEndpointSnapshot snapshot) => snapshot.Endpoints;
    }

    private sealed class RecordingActivator(
        FunctionEndpointSnapshot snapshot,
        FunctionRevisionActivationError? error
    ) : IFunctionRevisionActivator
    {
        public int Calls { get; private set; }
        public bool LastForceScaleFence { get; private set; }

        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false)
        {
            Calls++;
            LastForceScaleFence = forceScaleFence;
            return Task.FromResult<FunctionRevisionActivationOutcome>(error is { } failure ? failure : snapshot);
        }
    }

    private sealed class RejectingAdmissionLimiter : IFunctionPendingAdmissionLimiter
    {
        public FunctionPendingAdmissionLease? TryAcquire(
            string revisionId,
            string handlerName,
            long reservedBytes) => null;
    }

    private sealed class TrackingAdmissionLimiter : IFunctionPendingAdmissionLimiter
    {
        private int activeLeases;

        public int ActiveLeases => Volatile.Read(ref activeLeases);

        public FunctionPendingAdmissionLease TryAcquire(
            string revisionId,
            string handlerName,
            long reservedBytes)
        {
            Interlocked.Increment(ref activeLeases);
            return new FunctionPendingAdmissionLease(() => Interlocked.Decrement(ref activeLeases));
        }
    }

    private sealed class AllowingPublicRateLimiter : IFunctionPublicRateLimiter
    {
        public bool TryAcquire(string functionRoute) => true;
    }

    private sealed record RecordedAdmissionRelease(
        FunctionRevisionCoordinationKey Key,
        FunctionAdmissionReleaseRequest Request
    );

    private sealed class FakeAdmissionCoordinator(
        Func<FunctionRevisionCoordinationKey, FunctionAdmissionRequest, CancellationToken,
            Task<FunctionAdmissionDecision>>? acquire = null,
        Func<FunctionRevisionCoordinationKey, FunctionAdmissionRenewalRequest, CancellationToken,
            Task<FunctionAdmissionRenewalDecision>>? renew = null,
        TimeSpan? tokenLifetime = null
    ) : IFunctionAdmissionCoordinator
    {
        private readonly TaskCompletionSource firstRenewal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int AcquireCalls { get; private set; }
        public int RenewCalls { get; private set; }
        public Task FirstRenewal => firstRenewal.Task;
        public FunctionAdmissionRequest? LastAcquireRequest { get; private set; }
        public FunctionAdmissionToken? LastGrantedToken { get; private set; }
        public List<RecordedAdmissionRelease> Releases { get; } = [];

        public async Task<FunctionAdmissionDecision> AcquireAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            AcquireCalls++;
            LastAcquireRequest = request;
            if (acquire is not null)
                return await acquire(key, request, cancellationToken);

            LastGrantedToken = new FunctionAdmissionToken(
                request.AdmissionId,
                "admission-lease",
                "coordinator-incarnation",
                tokenLifetime is { } lifetime ? DateTimeOffset.UtcNow.Add(lifetime) : DateTimeOffset.MaxValue);
            return new FunctionAdmissionDecision(
                FunctionAdmissionDecisionKind.Granted,
                LastGrantedToken,
                FunctionAdmissionRejection.None,
                0,
                false);
        }

        public Task<FunctionAdmissionRenewalDecision> RenewAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionRenewalRequest request,
            CancellationToken cancellationToken = default)
        {
            RenewCalls++;
            firstRenewal.TrySetResult();
            return renew?.Invoke(key, request, cancellationToken) ?? Task.FromResult(
                new FunctionAdmissionRenewalDecision(
                    FunctionAdmissionRenewalDecisionKind.Renewed,
                    request.Token with
                    {
                        ExpiresAtUtc = tokenLifetime is { } lifetime
                            ? DateTimeOffset.UtcNow.Add(lifetime)
                            : DateTimeOffset.MaxValue,
                    }));
        }

        public Task<FunctionAdmissionReleaseDecision> ReleaseAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionReleaseRequest request,
            CancellationToken cancellationToken = default)
        {
            Releases.Add(new RecordedAdmissionRelease(key, request));
            return Task.FromResult(FunctionAdmissionReleaseDecision.Released);
        }

        public Task<FunctionRevisionCoordinatorSnapshot> GetSnapshotAsync(
            FunctionRevisionCoordinationKey key,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class BlockingRequestBodyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(
            byte[] buffer,
            int offset,
            int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) => throw new NotSupportedException();
    }

    private sealed class FakeTrafficCoordinator(
        Func<FunctionAppCoordinationKey, FunctionTrafficRequest, CancellationToken, Task<FunctionTrafficDecision>>?
            acquire = null
    ) : IFunctionTrafficCoordinator
    {
        public int Calls { get; private set; }

        public Task<FunctionTrafficDecision> TryAcquireAsync(
            FunctionAppCoordinationKey key,
            FunctionTrafficRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return acquire?.Invoke(key, request, cancellationToken) ?? Task.FromResult(
                new FunctionTrafficDecision(FunctionTrafficDecisionKind.Granted, FunctionTrafficRejection.None, 0));
        }
    }

    private sealed class RecordingMeterWriter : IFunctionMeterWriter
    {
        public List<FunctionMeterEvent> Events { get; } = [];

        public Task WriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(meterEvent);
            return Task.CompletedTask;
        }

        public Task TryWriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default) =>
            WriteAsync(meterEvent, cancellationToken);
    }

    private sealed class StallingPostStartMeterWriter : IFunctionMeterWriter
    {
        public int RequiredWrites { get; private set; }
        public int CancelledPostStartWrites { get; private set; }

        public Task WriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default)
        {
            RequiredWrites++;
            return Task.CompletedTask;
        }

        public async Task TryWriteAsync(FunctionMeterEvent meterEvent, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancelledPostStartWrites++;
            }
        }
    }

    private sealed class RecordingAgentClient : IFunctionAgentClient
    {
        public List<FunctionEndpoint> ReservedEndpoints { get; } = [];
        public List<FunctionEndpoint> ExecutedEndpoints { get; } = [];
        public List<FunctionEndpoint> ObservedEndpoints { get; } = [];
        public List<ReserveFunctionAttemptRequest> ReserveRequests { get; } = [];
        public List<ExecuteFunctionAttemptRequest> ExecuteRequests { get; } = [];

        public Func<FunctionEndpoint, ReserveFunctionAttemptRequest,
            FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>>? ReserveHandler { get; init; }

        public Func<FunctionEndpoint, string, ExecuteFunctionAttemptRequest,
            FunctionAgentProtocolResponse<StartFunctionAttemptResponse>>? ExecuteHandler { get; init; }

        public Func<FunctionEndpoint, string, FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>>?
            ObserveHandler { get; init; }

        public HttpFunctionInvocationResult CompletionResult { get; init; } = new(
            StatusCodes.Status200OK,
            [],
            Encoding.UTF8.GetBytes("ok"));

        public string? ObservedAgentInstanceId { get; init; }
        public Action? ObserveStarted { get; init; }

        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> ReserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            ReserveFunctionAttemptRequest request,
            CancellationToken cancellationToken)
        {
            ReservedEndpoints.Add(endpoint);
            ReserveRequests.Add(request);
            return Task.FromResult(ReserveHandler?.Invoke(endpoint, request) ?? SuccessfulReservation(request));
        }

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken)
        {
            ExecutedEndpoints.Add(endpoint);
            ExecuteRequests.Add(request);
            var response = ExecuteHandler?.Invoke(endpoint, attemptId, request) ??
                new FunctionAgentProtocolResponse<StartFunctionAttemptResponse>(
                    HttpStatusCode.Accepted,
                    new StartFunctionAttemptResponse(
                        attemptId,
                        Now,
                        false,
                        PoleFunctionProtocol.AttemptStatusPath(attemptId)),
                    null);
            return Task.FromResult(response);
        }

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken)
        {
            ObserveStarted?.Invoke();
            ObservedEndpoints.Add(endpoint);
            var response = ObserveHandler?.Invoke(endpoint, attemptId) ??
                new FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>(
                    HttpStatusCode.OK,
                    new FunctionAttemptStatusResponse(
                        ObservedAgentInstanceId ?? endpoint.TargetUid!,
                        Now,
                        new CompletedFunctionAttemptStatus(
                            attemptId,
                            Now,
                            Now,
                            FunctionAttemptOutcome.Succeeded,
                            CompletionResult,
                            null)),
                    null);
            return Task.FromResult(response);
        }

        public static FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse> SuccessfulReservation(
            ReserveFunctionAttemptRequest request) => new(
            HttpStatusCode.OK,
            new ReserveFunctionAttemptResponse(
                request.Attempt.AttemptId,
                "reservation-token",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddSeconds(5),
                false),
            null);
    }
}
