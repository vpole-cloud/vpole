// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Core.Kubernetes;
using Pole.ResultType;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceGroups;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>
///     A function whose pods run keeps serving when a check of its deployment only got no answer from the cluster.
///     The reconciler, the network policy writers and the check of the runtime cell are the real ones.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed partial class FunctionServingDuringOutageTests(
    MongoReplicaSetFixture fixture
) : RuntimeCellLifecycleTestBase(fixture)
{
    private readonly FakeKubernetesApi _api = new();
    private readonly ResourceDeploymentMetrics _metrics = new();

    private readonly ResourceDeploymentSettings _settings = new()
    {
        ClaimLeaseSeconds = 30, InitialRetryDelaySeconds = 1, MaximumRetryDelaySeconds = 10,
    };

    private k8s.Kubernetes _kubernetes = null!;
    private Func<DeploymentTargetLookupDto, LookupDeploymentTargetOutcome> _target = target => target;
    private Func<EnsureRuntimeCellIngressBaselineOutcome>? _baseline;
    private Func<ReconcileResourceEgressPolicyOutcome>? _egress;
    private ResourcePlacementCapability _capability = ResourcePlacementCapability.SingleTarget;
    private CreateFunctionAppResponse _created = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
        _kubernetes = _api.CreateClient();
        _api.AddNamespace("default")
            .Seed(
                new V1EndpointSlice
                {
                    ApiVersion = "discovery.k8s.io/v1",
                    Kind = "EndpointSlice",
                    Metadata = new V1ObjectMeta
                    {
                        Name = "kubernetes",
                        NamespaceProperty = "default",
                        Labels = new Dictionary<string, string> { ["kubernetes.io/service-name"] = "kubernetes" },
                    },
                    AddressType = "IPv4",
                    Endpoints = [new V1Endpoint { Addresses = ["192.0.2.1"] }],
                });
        await CreateServingAsync();
    }

    public override Task DisposeAsync()
    {
        _kubernetes.Dispose();
        _metrics.Dispose();
        return base.DisposeAsync();
    }

    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_serves_after_a_check_without_an_answer(Outage outage)
    {
        await RequestCheckAsync();
        Break(outage, IsEgressPolicy);

        await ReconcileAsync();

        await AssertFailedAsync("EgressPolicyReconciliationFailed");
        await AssertServesAsync();
    }

    [Fact]
    public async Task Function_serves_after_its_cell_failed_without_an_answer()
    {
        _api.Disconnect();
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertServesAsync();
    }

    [Fact]
    public async Task Function_serves_when_a_change_is_saved_after_its_cell_failed_without_an_answer()
    {
        _api.Disconnect();
        await FailCellAsync();

        (await Mediator.Send(Data.Change("outage", RevisionRequest(), ["changed"]))).RequireSuccess();

        Assert.IsType<WaitingForRuntimeCellResourceDeploymentState>((await DeploymentAsync()).State);
        await AssertServesAsync();
    }

    [Fact]
    public async Task New_revision_waits_for_the_cluster_and_the_old_one_keeps_serving()
    {
        (await Mediator.Send(Data.Change("outage", RevisionRequest(), ["changed"]))).RequireSuccess();
        _api.Disconnect(IsEgressPolicy);

        await ReconcileAsync();

        await AssertFailedAsync("EgressPolicyReconciliationFailed");
        await AssertServesAsync();
        var app = await AppAsync();
        Assert.Equal(_created.RevisionId, app.ActiveRevisionId);
        Assert.NotNull(app.PendingRevisionId);
        Assert.IsType<FunctionResourcePlacementNotReady>((await PlacementResolver().ResolveForStartAsync(app)).Value);

        _api.Restore();
        await RetryAsync();
        await ReconcileAsync();

        Assert.IsType<FunctionResourcePlacement>((await PlacementResolver().ResolveForStartAsync(app)).Value);
        Assert.False(Assert.IsType<FunctionResourcePlacement>(await ServingPlacementAsync()).RunningPodsOnly);
    }

    [Fact]
    public async Task Failed_checks_are_counted_and_repeated_while_the_function_serves()
    {
        await RequestCheckAsync();
        _api.Disconnect(IsEgressPolicy);
        await ReconcileAsync();
        var first = Assert.IsType<FailedResourceDeploymentState>((await DeploymentAsync()).State);

        await RetryAsync();
        await ReconcileAsync();

        var second = Assert.IsType<FailedResourceDeploymentState>((await DeploymentAsync()).State);
        Assert.Equal((first.FailureCode, first.AttemptCount + 1), (second.FailureCode, second.AttemptCount));
        Assert.True(second.Retryable);
        Assert.NotNull(second.RetryNotBeforeUtc);
        await AssertServesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_deployment_stops_serving_when_its_cell_fails_for_another_reason(bool otherReason)
    {
        _api.Disconnect();
        await FailCellAsync();
        (await Mediator.Send(Data.Change("outage", RevisionRequest(), ["changed"]))).RequireSuccess();
        await ChangeCellAsync(cell => cell.RequestReconciliation(cell.UpdatedAtUtc.AddMinutes(6)));
        await RecoverAsync();
        await AssertServesAsync();

        if (otherReason)
        {
            _api.Restore();
            _api.Fail(_ => true, HttpStatusCode.Forbidden, int.MaxValue);
        }

        await CheckCellAsync();
        Assert.IsType<FailedRuntimeCellState>((await CellAsync()).State);
        await RecoverAsync();

        Assert.IsType<WaitingForRuntimeCellResourceDeploymentState>((await DeploymentAsync()).State);
        if (otherReason)
            await AssertStoppedAsync();
        else
            await AssertServesAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Record_that_was_stored_without_the_value_stops_the_function(bool deployment)
    {
        if (deployment)
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.Id == _created.Placement.DeploymentId,
                Builders<ResourceDeployment>.Update.Unset(item => item.OnlyMissingAnswersSinceSuccess));
        else
            await DbContext.RuntimeCells.UpdateOneAsync(
                item => item.Id == _created.Placement.RuntimeCellId,
                Builders<RuntimeCell>.Update.Unset(item => item.OnlyMissingAnswersSinceReady));
        _api.Disconnect();
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertStoppedAsync();
    }

    [Fact]
    public async Task Deletion_stops_the_function_while_the_cluster_does_not_answer()
    {
        await RequestCheckAsync();
        _api.Disconnect(IsEgressPolicy);
        await ReconcileAsync();
        await AssertServesAsync();

        await ChangeDeploymentAsync(deployment => deployment.RequestDeletion(DateTime.UtcNow));
        await AssertStoppedAsync();
    }

    /// <summary>Answers that are no missing answer, so a failure with one of them stops the function.</summary>
    public enum Refusal
    {
        Unauthorized,
        Forbidden,
        Conflict,
        Invalid,
        ServerError,
        Certificate,
        Unreadable,
    }

    [Theory]
    [InlineData(Refusal.Unauthorized)]
    [InlineData(Refusal.Forbidden)]
    [InlineData(Refusal.Conflict)]
    [InlineData(Refusal.Invalid)]
    [InlineData(Refusal.ServerError)]
    [InlineData(Refusal.Certificate)]
    [InlineData(Refusal.Unreadable)]
    public async Task Function_stops_after_any_other_failure_of_a_check(Refusal refusal)
    {
        await RequestCheckAsync();
        Refuse(refusal, IsEgressPolicy);

        await ReconcileAsync();

        await AssertFailedAsync("EgressPolicyReconciliationFailed");
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(Refusal.Unauthorized)]
    [InlineData(Refusal.Forbidden)]
    [InlineData(Refusal.Conflict)]
    [InlineData(Refusal.Invalid)]
    [InlineData(Refusal.ServerError)]
    [InlineData(Refusal.Certificate)]
    [InlineData(Refusal.Unreadable)]
    public async Task Function_stops_after_its_cell_failed_with_any_other_failure(Refusal refusal)
    {
        Refuse(refusal, request => request.Resource == "networkpolicies");
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData("egress", Outage.Connection)]
    [InlineData("egress", Outage.Timeout)]
    [InlineData("egress", Outage.ServiceUnavailable)]
    [InlineData("function-gateway", Outage.Connection)]
    [InlineData("function-gateway", Outage.Timeout)]
    [InlineData("function-gateway", Outage.ServiceUnavailable)]
    public async Task Function_stops_when_the_repair_of_a_changed_rule_gets_no_answer(string purpose, Outage outage)
    {
        await RequestCheckAsync();
        var name = $"pole-{purpose}-{_created.Placement.DeploymentId}";
        await ChangePolicyAsync(name);
        Break(outage, request => request.Is("update", "networkpolicies", name));

        await ReconcileAsync();

        Assert.IsType<FailedResourceDeploymentState>((await DeploymentAsync()).State);
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_stops_when_a_missing_rule_is_only_restored_without_its_content(Outage outage)
    {
        await RequestCheckAsync();
        var name = $"pole-egress-{_created.Placement.DeploymentId}";
        _api.Delete<V1NetworkPolicy>((await CellAsync()).KubernetesNamespace, name);
        Break(outage, request => request.Is("update", "networkpolicies", name));

        await ReconcileAsync();

        await AssertFailedAsync("EgressPolicyReconciliationFailed");
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_stops_when_the_cell_sees_a_changed_rule_and_the_repair_gets_no_answer(Outage outage)
    {
        await ChangePolicyAsync("pole-default-deny-ingress");
        Break(outage, request => request.Is("update", "networkpolicies"));
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_stops_when_the_repair_of_a_relaxed_pod_security_level_gets_no_answer(Outage outage)
    {
        var name = (await CellAsync()).KubernetesNamespace;
        _api.Modify<V1Namespace>(
            null,
            name,
            item => item.Metadata.Labels["pod-security.kubernetes.io/enforce"] = "privileged");
        Break(outage, request => request.Is("patch", "namespaces"));
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertStoppedAsync();
    }

    /// <summary>The checks of the cell never see the changed rule, because the whole cluster is silent by then.</summary>
    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_stops_when_only_a_check_of_the_deployment_saw_a_changed_rule_of_the_cell(Outage outage)
    {
        await RequestCheckAsync();
        await ChangePolicyAsync("pole-default-deny-ingress");
        Break(outage, request => request.Is("update", "networkpolicies"));
        await Record.ExceptionAsync(ReconcileAsync);

        _api.Disconnect();
        await FailCellAsync();
        await RetryAsync();
        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertStoppedAsync();
    }

    /// <summary>The cell is still ready, and only an earlier check that ended without a result saw the change.</summary>
    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    public async Task Function_stops_when_an_interrupted_check_saw_a_changed_rule_and_the_next_gets_no_answer(
        Outage outage)
    {
        await RequestCheckAsync();
        await ChangePolicyAsync("pole-default-deny-ingress");
        Break(outage, request => request.Is("update", "networkpolicies"));
        await Record.ExceptionAsync(ReconcileAsync);
        Assert.IsType<ReconcilingResourceDeploymentState>((await DeploymentAsync()).State);

        _api.Fail(_ => true, HttpStatusCode.ServiceUnavailable, int.MaxValue);
        await RetryAsync();
        await ReconcileAsync();

        await AssertFailedAsync("IngressBaselineUnavailable");
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Result_of_a_cell_check_does_not_hide_what_another_check_saw_meanwhile(bool succeeds)
    {
        await ChangeCellAsync(cell => cell.RequestVerification(cell.UpdatedAtUtc.AddMinutes(6)));
        var verifying = await CellAsync();

        await CheckCellAsync(async (cell, _) =>
        {
            await CreateLifecyclePersistence(DateTime.UtcNow).RecordOtherFailureAsync(cell);
            return succeeds
                ? Unit.Value
                : new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace, ClusterDidNotAnswer: true);
        });

        var unfinished = await CellAsync();
        Assert.False(unfinished.OnlyMissingAnswersSinceReady);
        Assert.Equal(verifying with { OnlyMissingAnswersSinceReady = false }, unfinished);

        // The check is not lost: its repetition decides.
        await CheckCellAsync();
        var ready = await CellAsync();
        Assert.IsType<ReadyRuntimeCellState>(ready.State);
        Assert.True(ready.OnlyMissingAnswersSinceReady);
    }

    [Fact]
    public async Task Outage_does_not_release_a_function_that_was_stopped_for_its_network_rules()
    {
        await RequestCheckAsync();
        _api.Fail(IsEgressPolicy, HttpStatusCode.Forbidden);
        await ReconcileAsync();
        await AssertStoppedAsync();

        _api.Disconnect(IsEgressPolicy, times: 1);
        await RetryAsync();
        await ReconcileAsync();
        await AssertStoppedAsync();

        // The next success starts again from the beginning.
        await RetryAsync();
        await ReconcileAsync();
        Assert.IsType<AppliedResourceDeploymentState>((await DeploymentAsync()).State);
        await RequestCheckAsync();
        _api.Disconnect(IsEgressPolicy);
        await ReconcileAsync();
        await AssertServesAsync();
    }

    /// <summary>Everything that ends the first call of a check without an HTTP status.</summary>
    public enum LostCall
    {
        Connection,
        Timeout,
        Certificate,
        Unreadable,
    }

    [Theory]
    [InlineData(LostCall.Connection, "KubernetesTransportFailed")]
    [InlineData(LostCall.Timeout, "KubernetesRequestTimedOut")]
    [InlineData(LostCall.Certificate, "KubernetesTransportFailed")]
    [InlineData(LostCall.Unreadable, "KubernetesRequestFailed")]
    public async Task Stopped_function_stays_stopped_when_the_first_call_of_the_next_check_is_lost(
        LostCall lost,
        string code)
    {
        await RequestCheckAsync();
        _api.Fail(IsEgressPolicy, HttpStatusCode.Forbidden);
        await ReconcileAsync();
        await AssertStoppedAsync();

        Lose(lost);
        await RetryAsync();
        await ReconcileAsync();

        await AssertFailedAsync(code);
        await AssertStoppedAsync();
    }

    /// <summary>
    ///     A failure would end the private access sessions to the workload, which every resource type can have. So the
    ///     check only stays unfinished, and the recovery job repeats it.
    /// </summary>
    [Theory]
    [InlineData(LostCall.Connection)]
    [InlineData(LostCall.Timeout)]
    [InlineData(LostCall.Certificate)]
    [InlineData(LostCall.Unreadable)]
    public async Task Healthy_deployment_does_not_fail_when_the_first_call_of_a_check_is_lost(LostCall lost)
    {
        await RequestCheckAsync();
        Lose(lost);

        Assert.NotNull(await Record.ExceptionAsync(ReconcileAsync));

        var deployment = await DeploymentAsync();
        Assert.IsType<ReconcilingResourceDeploymentState>(deployment.State);
        Assert.True(deployment.ServesAppliedGeneration);
        Assert.False(Assert.IsType<FunctionResourcePlacement>(await ServingPlacementAsync()).RunningPodsOnly);
    }

    [Fact]
    public async Task Deployment_that_was_never_applied_does_not_fail_when_the_first_call_of_a_check_is_lost()
    {
        await RequestCheckAsync();
        await ChangeDeploymentAsync(deployment => deployment with
        {
            ObservedGeneration = 0, OnlyMissingAnswersSinceSuccess = false,
        });
        Lose(LostCall.Connection);

        Assert.NotNull(await Record.ExceptionAsync(ReconcileAsync));

        Assert.IsType<ReconcilingResourceDeploymentState>((await DeploymentAsync()).State);
    }

    private void Lose(LostCall lost)
    {
        switch (lost)
        {
            case LostCall.Connection:
                Break(Outage.Connection, _ => true);
                break;
            case LostCall.Timeout:
                Break(Outage.Timeout, _ => true);
                break;
            case LostCall.Certificate:
                Refuse(Refusal.Certificate, _ => true);
                break;
            default:
                Refuse(Refusal.Unreadable, _ => true);
                break;
        }
    }

    private static readonly HttpOperationException Overloaded = Refused(HttpStatusCode.ServiceUnavailable);

    /// <summary>
    ///     Every failure code of a check, with a cause that produces it and what it means for a serving function. Most
    ///     codes stop it even when their cause sounds temporary, because they are not an answer of the cluster.
    /// </summary>
    private static readonly (string Code, bool Serves, Func<FunctionServingDuringOutageTests, Task> Cause)[] Codes =
    [
        ("KubernetesTransportFailed", true, test => test.BreakSecondBaseline(Outage.Connection)),
        ("KubernetesTransportFailed", false, test => test.Egress(() => throw UntrustedCertificate())),
        ("KubernetesRequestTimedOut", true, test => test.BreakSecondBaseline(Outage.Timeout)),
        ("KubernetesRequestFailed", true, test => test.Egress(() => throw Overloaded)),
        ("KubernetesRequestFailed", false, test => test.Egress(() => throw Refused(HttpStatusCode.Forbidden))),
        ("IngressBaselineUnavailable", true, test => test.FailCreate("namespaces", HttpStatusCode.ServiceUnavailable)),
        ("IngressBaselineUnavailable", true,
            test => test.FailCreate("networkpolicies", HttpStatusCode.TooManyRequests)),
        ("IngressBaselineUnavailable", false, test => test.FailCreate("namespaces", HttpStatusCode.Forbidden)),
        ("IngressBaselineUnavailable", false, test => test.FailCreate("networkpolicies", HttpStatusCode.Forbidden)),
        ("IngressBaselineUnavailable", false, test => test.Baseline(id => new RuntimeCellIngressBaselineNotReady(id))),
        ("EgressPolicyReconciliationFailed", true,
            test => test.Fail("endpointslices", HttpStatusCode.ServiceUnavailable)),
        ("EgressPolicyReconciliationFailed", false,
            test => test.Egress(() => new ResourceEgressPolicyNotApplied(OwnershipConflict: true))),
        ("KubernetesApiAddressUnavailable", false, test => test.Fail("endpointslices", HttpStatusCode.Forbidden)),
        ("NetworkDestinationUnavailable", false,
            test => test.Egress(() => new ResourceEgressPolicyDestinationUnavailable("telemetry/collector"))),
        ("MetricsPolicyReconciliationFailed", true,
            test => test.FailPolicy("telemetry-metrics", HttpStatusCode.BadGateway)),
        ("MetricsPolicyReconciliationFailed", false,
            test => test.FailPolicy("telemetry-metrics", HttpStatusCode.Forbidden)),
        ("FunctionGatewayIngressUnavailable", true,
            test => test.FailPolicy("function-gateway", HttpStatusCode.GatewayTimeout)),
        ("FunctionGatewayIngressUnavailable", false,
            test => test.FailPolicy("function-gateway", HttpStatusCode.Forbidden)),
        ("RuntimeCellNotReady", true, test => test.FailCellAsync(() => test._api.Disconnect())),
        ("RuntimeCellNotReady", false,
            test => test.FailCellAsync(() => test._api.Fail(_ => true, HttpStatusCode.Forbidden, int.MaxValue))),
        ("DeploymentTargetNotFound", false, test => test.Unavailable(DeploymentTargetUnavailableReason.NotFound)),
        ("DeploymentTargetDisabled", false, test => test.Unavailable(DeploymentTargetUnavailableReason.Disabled)),
        ("DeploymentTargetDefaultNotConfigured", false,
            test => test.Unavailable(DeploymentTargetUnavailableReason.DefaultNotConfigured)),
        ("DeploymentTargetConnectionUnavailable", false,
            test => test.Unavailable(DeploymentTargetUnavailableReason.ConnectionUnavailable)),
        ("DeploymentTargetDisabled", false, test => test.Target(target => target with { Enabled = false })),
        ("NetworkPolicyEnforcementRequired", false, test => test.Target(target => target with
        {
            NetworkPolicy = target.NetworkPolicy with { Readiness = NetworkPolicyReadiness.EnforcementRequired },
        })),
        ("PlacementOwnershipMismatch", false,
            test => test.ChangeCellAsync(cell => cell with { KubernetesNamespace = "pole-other" })),
        ("IngressBaselinePlacementMismatch", false,
            test => test.Baseline(id => new RuntimeCellIngressBaselinePlacementMismatch(id))),
        ("PlacementCapabilityMismatch", false, test =>
        {
            test._capability = ResourcePlacementCapability.MultiTarget;
            return Task.CompletedTask;
        }),
        ("FunctionAppNotFound", false,
            test => test.DbContext.FunctionApps.DeleteOneAsync(app => app.Id == test._created.FunctionAppId)),
        ("FunctionConfigurationPending", false,
            test => test.ChangeAppAsync(app => app with { DesiredState = FunctionAppDesiredState.Prepared })),
        ("FunctionPlacementMismatch", false, test => test.ChangeAppAsync(app => app with
        {
            Placement = app.Placement with { RuntimeCellId = "507f1f77bcf86cd799439099" },
        })),
    ];

    /// <summary>These codes only end a deletion, and a function that is being deleted never serves.</summary>
    private static readonly string[] DeletionCodes =
    [
        "NetworkPolicyRemovalPending", "FunctionGatewayIngressCleanupUnavailable", "FunctionRevisionDeleteFailed",
    ];

    [Fact]
    public async Task Failure_code_and_its_cause_decide_whether_the_function_serves()
    {
        await RequestCheckAsync();
        var (deployment, cell, app) = (await DeploymentAsync(), await CellAsync(), await AppAsync());
        var actual = new List<string>();
        foreach (var (_, _, cause) in Codes)
        {
            await cause(this);
            await ReconcileAsync();
            var checkedDeployment = await DeploymentAsync();
            actual.Add(
                Describe(
                    (checkedDeployment.State as FailedResourceDeploymentState)?.FailureCode ??
                    checkedDeployment.State.GetType().Name,
                    checkedDeployment.KeepsServingWithoutAnswer));

            // The next cause starts from the same serving function.
            _api.Restore();
            (_target, _baseline, _egress) = (target => target, null, null);
            _capability = ResourcePlacementCapability.SingleTarget;
            await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, deployment);
            await DbContext.RuntimeCells.ReplaceOneAsync(item => item.Id == cell.Id, cell);
            await DbContext.FunctionApps.ReplaceOneAsync(
                item => item.Id == app.Id,
                app,
                new ReplaceOptions { IsUpsert = true });
        }

        Assert.Equal(Codes.Select(item => Describe(item.Code, item.Serves)), actual);
    }

    private static string Describe(string code, bool serves) => $"{code}: {(serves ? "serves" : "stops")}";

    [Fact]
    public void Every_failure_code_of_a_check_has_a_decision()
    {
        var sources = new[]
        {
            "src/features/ResourceDeployments/ResourceDeployments.Application/Reconciliation/ResourceDeploymentReconciler.cs",
            "src/features/Functions/Functions.Runtime/Kubernetes/FunctionResourceDeploymentAdapter.cs",
        };
        var codes = sources
            .SelectMany(source =>
                FailureCode()
                    .Matches(File.ReadAllText(Path.Combine(FindRepositoryRoot(), source)))
                    .Select(match => match.Groups[1].Value))
            .Concat(Enum.GetNames<DeploymentTargetUnavailableReason>().Select(reason => $"DeploymentTarget{reason}"));

        Assert.Equal(
            Codes.Select(item => item.Code).Concat(DeletionCodes).Distinct().Order(StringComparer.Ordinal),
            codes.Distinct().Order(StringComparer.Ordinal));
    }

    // A code is the only kind of string there that is one capitalized word of several parts.
    [GeneratedRegex("\"([A-Z][a-z]+(?:[A-Z][a-z]+)+)\"")]
    private static partial Regex FailureCode();

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pole.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    /// <summary>The first call of a check has no failure code when the connection is lost.</summary>
    private Task BreakSecondBaseline(Outage outage)
    {
        var calls = 0;
        Break(outage, request => request.Is("create", "namespaces") && ++calls > 1);
        return Task.CompletedTask;
    }

    private static HttpRequestException UntrustedCertificate() => new(
        HttpRequestError.SecureConnectionError,
        "The SSL connection could not be established.",
        new AuthenticationException("The remote certificate was rejected."));

    private Task Egress(Func<ReconcileResourceEgressPolicyOutcome> outcome)
    {
        _egress = outcome;
        return Task.CompletedTask;
    }

    private Task Baseline(Func<string, EnsureRuntimeCellIngressBaselineOutcome> outcome)
    {
        _baseline = () => outcome(_created.Placement.RuntimeCellId);
        return Task.CompletedTask;
    }

    private Task Unavailable(DeploymentTargetUnavailableReason reason) => Egress(() =>
        throw new DeploymentTargetUnavailableException(_created.Placement.DeploymentTargetId, reason));

    private Task Target(Func<DeploymentTargetLookupDto, LookupDeploymentTargetOutcome> change)
    {
        _target = change;
        return Task.CompletedTask;
    }

    private Task Fail(string resource, HttpStatusCode status)
    {
        _api.Fail(request => request.Resource == resource, status, int.MaxValue);
        return Task.CompletedTask;
    }

    private Task FailCreate(string resource, HttpStatusCode status)
    {
        _api.Fail(request => request.Is("create", resource), status, int.MaxValue);
        return Task.CompletedTask;
    }

    private Task FailPolicy(string purpose, HttpStatusCode status)
    {
        _api.Fail(request => IsPolicy(request, purpose), status, int.MaxValue);
        return Task.CompletedTask;
    }

    private static HttpOperationException Refused(HttpStatusCode status) => new("Refused.")
    {
        Response = new HttpResponseMessageWrapper(new HttpResponseMessage(status), ""),
    };

    private void Refuse(Refusal refusal, Func<FakeKubernetesRequest, bool> match)
    {
        switch (refusal)
        {
            case Refusal.Certificate:
                _api.Break(match, UntrustedCertificate);
                break;
            case Refusal.Unreadable:
                _api.Respond(match, HttpStatusCode.OK, "<html></html>", int.MaxValue);
                break;
            default:
                _api.Fail(
                    match,
                    refusal switch
                    {
                        Refusal.Unauthorized => HttpStatusCode.Unauthorized,
                        Refusal.Forbidden => HttpStatusCode.Forbidden,
                        Refusal.Conflict => HttpStatusCode.Conflict,
                        Refusal.Invalid => HttpStatusCode.UnprocessableEntity,
                        _ => HttpStatusCode.InternalServerError,
                    },
                    int.MaxValue);
                break;
        }
    }

    private void Break(Outage outage, Func<FakeKubernetesRequest, bool> match)
    {
        switch (outage)
        {
            case Outage.Connection:
                _api.Disconnect(match);
                break;
            case Outage.Timeout:
                _api.Break(
                    match,
                    () => new TaskCanceledException("Kubernetes stopped answering.", new TimeoutException()));
                break;
            case Outage.ServiceUnavailable:
                _api.Fail(match, HttpStatusCode.ServiceUnavailable, int.MaxValue);
                break;
        }
    }

    private bool IsEgressPolicy(FakeKubernetesRequest request) => IsPolicy(request, "egress");

    private bool IsPolicy(FakeKubernetesRequest request, string purpose) => request.Resource == "networkpolicies" &&
        $"{request.Name}{request.Body}".Contains(
            $"pole-{purpose}-{_created.Placement.DeploymentId}",
            StringComparison.Ordinal);

    /// <summary>Someone else opens a policy that vPole wrote.</summary>
    private async Task ChangePolicyAsync(string name) => _api.Modify<V1NetworkPolicy>(
        (await CellAsync()).KubernetesNamespace,
        name,
        policy =>
        {
            policy.Spec.Ingress = [new V1NetworkPolicyIngressRule()];
            policy.Spec.PolicyTypes = ["Ingress"];
        });

    private async Task AssertServesAsync() => Assert.True(
        Assert.IsType<FunctionResourcePlacement>(await ServingPlacementAsync()).RunningPodsOnly);

    private async Task AssertStoppedAsync() =>
        Assert.IsType<FunctionResourcePlacementNotReady>(await ServingPlacementAsync());

    private async Task<object?> ServingPlacementAsync() =>
        (await PlacementResolver().ResolveForServingAsync(await AppAsync())).Value;

    private FunctionResourcePlacementResolver PlacementResolver() =>
        new(Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>());

    /// <summary>The job that looks at each deployment every minute.</summary>
    private Task RecoverAsync() => new RecoverResourceDeploymentOperation(
        DbContext.ResourceDeployments,
        (operation, ct) => DbContext.RunOutcomeInTransactionAsync(operation, cancellationToken: ct),
        Fixture.StoreOutboxWrites,
        Services.GetRequiredService<LoadResourcePlacementInTransaction>()).InvokeAsync(
        _created.Placement.DeploymentId,
        DateTime.UtcNow);

    private async Task AssertFailedAsync(string code)
    {
        var failed = Assert.IsType<FailedResourceDeploymentState>((await DeploymentAsync()).State);
        Assert.Equal(code, failed.FailureCode);
        Assert.True(failed.Retryable);
    }

    /// <summary>Creates a function, applies its deployment through the reconciler and promotes its revision.</summary>
    private async Task CreateServingAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        _created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "outage",
                $"outage-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
        await CheckCellAsync();
        await ChangeDeploymentAsync(deployment => deployment.MarkRuntimeCellReady(DateTime.UtcNow));
        await ReconcileAsync();
        Assert.IsType<AppliedResourceDeploymentState>((await DeploymentAsync()).State);
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
            Data.TenantId,
            _created.FunctionAppId,
            _created.RevisionId)).RequireLifecycleSuccess();
        (await Services.GetRequiredService<PromoteFunctionRevision>()(
            Data.TenantId,
            _created.FunctionAppId,
            _created.RevisionId)).RequireLifecycleSuccess();
    }

    private Task FailCellAsync(Action breakCluster)
    {
        breakCluster();
        return FailCellAsync();
    }

    /// <summary>Runs the checks of the ready cell until it fails.</summary>
    private async Task FailCellAsync()
    {
        await ChangeCellAsync(cell => cell.RequestVerification(cell.UpdatedAtUtc.AddMinutes(6)));
        for (var attempt = 0; attempt < RuntimeCell.VerificationAttempts; attempt++)
            await CheckCellAsync();
        Assert.IsType<FailedRuntimeCellState>((await CellAsync()).State);
    }

    private Task CheckCellAsync() => CheckCellAsync(CellManager().EnsureCreatedAsync);

    private async Task CheckCellAsync(EnsureRuntimeCellNamespace ensureNamespace)
    {
        var cell = await CellAsync();
        var due = (cell.State as VerifyingRuntimeCellState)?.NextCheckAtUtc ?? cell.UpdatedAtUtc;
        await CreateReconciliationProgress(due, ensureNamespace).HandleAsync(ReconciliationEvent(cell));
    }

    /// <summary>Starts the next attempt after a failed one, or after one that ended without a result.</summary>
    private Task RetryAsync() => ChangeDeploymentAsync(deployment =>
        deployment.State is ReconcilingResourceDeploymentState
            ? deployment.RecoverStaleClaim(DateTime.UtcNow)
            : deployment.Retry(DateTime.UtcNow));

    private KubernetesEnsureRuntimeCellIngressBaseline RealBaseline() => new(
        CreateLifecyclePersistence(DateTime.UtcNow),
        CellManager().EnsureCreatedAsync);

    private Task RequestCheckAsync() =>
        ChangeDeploymentAsync(deployment => deployment.RequestVerification(DateTime.UtcNow));

    private async Task ReconcileAsync()
    {
        var current = await DeploymentAsync();
        await Reconciler()
            .HandleAsync(
                current.TenantId,
                current.Id,
                current.RuntimeCellId,
                current.DesiredGeneration,
                current.DesiredOperation);
    }

    private KubernetesRuntimeCellNamespaceManager CellManager() => new(new FixedKubernetesClientProvider(_kubernetes));

    private ResourceDeploymentReconciler Reconciler()
    {
        var provider = new FixedKubernetesClientProvider(_kubernetes);
        var completion = new ResourceDeploymentCompletionPersistence(
            DbContext.ResourceDeployments,
            (operation, ct) => DbContext.RunOutcomeInTransactionAsync(operation, cancellationToken: ct),
            (
                session, writes,
                ct) => Fixture.StoreOutboxWrites(session, writes, ct));
        EnsureRuntimeCellIngressBaseline baseline = (request, ct) => _baseline is { } fixedBaseline
            ? Task.FromResult(fixedBaseline())
            : RealBaseline()
                .InvokeAsync(
                    request.TenantId,
                    request.RuntimeCellId,
                    request.DeploymentTargetId,
                    request.KubernetesNamespace,
                    ct);
        LoadPolicyDeployment loadDeployment = new MongoLoadPolicyDeployment(DbContext.ResourceDeployments).InvokeAsync;
        LookupDeploymentTarget lookupTarget = (id, _) => Task.FromResult(_target(DefaultTarget(id)));
        var ingress = new KubernetesResourceIngressPolicyManager(
            loadDeployment,
            lookupTarget,
            baseline,
            provider,
            new ResourceIngressPolicyCatalog([FunctionIngressPolicyDefinition.Gateway]));
        var adapter = new FunctionResourceDeploymentAdapter(
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadFunctionAppRevisions>(),
            Services.GetRequiredService<LoadFunctionAppRevisionReferences>(),
            new FunctionRevisionKubernetesManager(
                provider,
                lookupTarget,
                baseline,
                [],
                Services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new NetworkPolicyWaitOptions())),
            new FunctionFinishedRevisionCleanup(
                Services.GetRequiredService<LoadFunctionAppRevisions>(),
                provider,
                NullLogger<FunctionFinishedRevisionCleanup>.Instance),
            ingress.InvokeAsync,
            (_, _) => Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>([]),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);
        return new ResourceDeploymentReconciler(
            new ClaimResourceDeploymentOperation(
                DbContext.ResourceDeployments,
                _settings,
                TimeProvider.System,
                new MongoRunTransaction(Fixture.Client),
                Fixture.StoreOutboxWrites).InvokeAsync,
            new PersistResourceDeploymentSuccessOperation(completion, TimeProvider.System).InvokeAsync,
            new PersistResourceDeploymentFailureOperation(
                completion,
                new ResourceDeploymentRetryDelayPolicy(_settings),
                TimeProvider.System).InvokeAsync,
            Services.GetRequiredService<LoadResourcePlacement>(),
            _ => (adapter, _capability),
            lookupTarget,
            baseline,
            (request, ct) => _egress is { } egress
                ? Task.FromResult(egress())
                : new KubernetesResourceEgressPolicyManager(
                    new KubernetesResourcePolicyWriter(loadDeployment, lookupTarget, baseline, provider),
                    provider,
                    TimeProvider.System).InvokeAsync(request, ct),
            ingress.InvokeMetricsAsync,
            new KubernetesResourcePolicyRemover(baseline, provider).InvokeAsync,
            _metrics,
            NullLogger<ResourceDeploymentReconciler>.Instance);
    }

    private static DeploymentTargetLookupDto DefaultTarget(string id)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().ToLookupDto();
        return target with
        {
            Id = id,
            Enabled = true,
            NetworkPolicy = new DeploymentTargetNetworkPolicyDto(
                NetworkPolicyEnforcementStatus.Supported,
                NetworkPolicyReadiness.EnforcementAttested,
                NetworkPolicyReason.OperatorAttestedSupported,
                DateTime.UnixEpoch,
                NetworkPolicyEvidenceSource.OperatorAttestation,
                OverrideEnabled: false,
                EnforcedFromPodStart: false),
            WorkloadConfiguration = target.WorkloadConfiguration with
            {
                NetworkSources = new DeploymentTargetNetworkSourcesDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                        FunctionResourceDeployment.GatewaySourceName,
                        new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
            },
        };
    }

    private async Task ChangeDeploymentAsync(Func<ResourceDeployment, ResourceDeployment> change)
    {
        var current = await DeploymentAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private async Task ChangeCellAsync(Func<RuntimeCell, RuntimeCell> change)
    {
        var current = await CellAsync();
        await DbContext.RuntimeCells.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private async Task ChangeAppAsync(Func<FunctionApp, FunctionApp> change)
    {
        var current = await AppAsync();
        await DbContext.FunctionApps.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private Task<ResourceDeployment> DeploymentAsync() => DbContext.ResourceDeployments
        .Find(item => item.Id == _created.Placement.DeploymentId)
        .SingleAsync();

    private Task<RuntimeCell> CellAsync() =>
        DbContext.RuntimeCells.Find(item => item.Id == _created.Placement.RuntimeCellId).SingleAsync();

    private Task<FunctionApp> AppAsync() =>
        DbContext.FunctionApps.Find(item => item.Id == _created.FunctionAppId).SingleAsync();

    private static FunctionAppSpec RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
        ],
        InternetAccess: true);

    public enum Outage
    {
        Connection,
        Timeout,
        ServiceUnavailable,
    }
}
