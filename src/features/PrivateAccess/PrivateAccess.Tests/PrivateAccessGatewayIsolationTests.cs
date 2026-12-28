// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Runtime;
using Pole.Features.ResourceGroups.Contracts;
using Xunit;
using PersistedGateway = Pole.Features.PrivateAccess.Contracts.PrivateAccessGatewayRegistration;

namespace Pole.Features.PrivateAccess.Tests;

/// <summary>
///     What an existing gateway does when the check of its isolation fails. The check runs every 5 seconds. A check
///     that succeeds goes on to Kubernetes, which this test does not have, so it ends with an exception.
/// </summary>
public sealed class PrivateAccessGatewayIsolationTests
{
    private const string Cell = "cccccccccccccccccccccccc";

    private readonly PrivateAccessGatewayEndpointSnapshot _endpoint = new(
        "redis",
        Cell,
        new string('d', 24),
        "runtime-a",
        "redis",
        6379,
        6379);

    private readonly PrivateAccessGatewayIdentity _identity = new(
        new string('a', 24),
        new string('b', 24),
        PrivateAccessGatewayIds.StableId(new string('a', 24), new string('b', 24)),
        1,
        1);

    private readonly ManualTime _time = new();
    private readonly PrivateAccessIsolationGrace _grace;
    private readonly List<PrivateAccessGatewayEndpointSnapshot> _endpoints;

    private Func<string, EnsureRuntimeCellIngressBaselineOutcome>
        _baseline = _ => new RuntimeCellIngressBaselineReady();

    private LookupDeploymentTargetOutcome _target = Target();
    private int _withdrawals;

    public PrivateAccessGatewayIsolationTests()
    {
        _grace = new PrivateAccessIsolationGrace(_time);
        _endpoints = [_endpoint];
    }

    public static TheoryData<EnsureRuntimeCellIngressBaselineOutcome> NoAnswer =>
    [
        new RuntimeCellIngressBaselineNamespaceUnavailable(Cell),
        new RuntimeCellIngressBaselinePolicyUnavailable(Cell),
        new RuntimeCellIngressBaselineDefaultTargetNotConfigured(Cell),
        new RuntimeCellIngressBaselineTargetConnectionUnavailable(Cell),
    ];

    public static TheoryData<EnsureRuntimeCellIngressBaselineOutcome> ClearAnswer =>
    [
        new RuntimeCellIngressBaselineNotReady(Cell),
        new RuntimeCellIngressBaselinePlacementMismatch(Cell),
        new RuntimeCellIngressBaselineNamespaceOwnershipConflict(Cell),
        new RuntimeCellIngressBaselinePolicyOwnershipConflict(Cell),
        new RuntimeCellIngressBaselineTargetNotFound(Cell),
        new RuntimeCellIngressBaselineTargetDisabled(Cell),
    ];

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public async Task Check_without_an_answer_keeps_the_gateway_for_90_seconds(
        EnsureRuntimeCellIngressBaselineOutcome outcome)
    {
        _baseline = _ => outcome;
        for (var seconds = 0; seconds < 90; seconds += 5)
        {
            await RunAsync();
            Assert.Equal(0, _withdrawals);
            _time.Advance(5);
        }

        await RunAsync();
        Assert.Equal(1, _withdrawals);
    }

    [Fact]
    public async Task Limit_needs_three_attempts_even_after_90_seconds()
    {
        _baseline = _ => new RuntimeCellIngressBaselinePolicyUnavailable(Cell);
        await RunAsync();
        _time.Advance(200);
        await RunAsync();
        Assert.Equal(0, _withdrawals);

        await RunAsync();
        Assert.Equal(1, _withdrawals);
    }

    [Fact]
    public async Task Success_starts_the_limit_again()
    {
        var failing = new RuntimeCellIngressBaselinePolicyUnavailable(Cell);
        _baseline = _ => failing;
        for (var i = 0; i < 17; i++)
        {
            await RunAsync();
            _time.Advance(5);
        }

        _baseline = _ => new RuntimeCellIngressBaselineReady();
        await RunAsync();
        _time.Advance(5);
        _baseline = _ => failing;
        for (var seconds = 0; seconds < 90; seconds += 5)
        {
            await RunAsync();
            _time.Advance(5);
        }

        Assert.Equal(0, _withdrawals);
        await RunAsync();
        Assert.Equal(1, _withdrawals);
    }

    [Fact]
    public async Task Exception_neither_counts_nor_starts_the_limit_again()
    {
        _baseline = _ => throw new HttpRequestException("unreachable");
        for (var i = 0; i < 40; i++)
        {
            await RunAsync();
            _time.Advance(5);
        }

        Assert.Equal(0, _withdrawals);

        _baseline = _ => new RuntimeCellIngressBaselinePolicyUnavailable(Cell);
        await RunAsync();
        await RunAsync();
        _baseline = _ => throw new HttpRequestException("unreachable");
        _time.Advance(90);
        await RunAsync();
        Assert.Equal(0, _withdrawals);
        _baseline = _ => new RuntimeCellIngressBaselinePolicyUnavailable(Cell);
        await RunAsync();
        Assert.Equal(1, _withdrawals);
    }

    [Theory]
    [MemberData(nameof(ClearAnswer))]
    public async Task Clear_answer_withdraws_the_gateway_at_once(EnsureRuntimeCellIngressBaselineOutcome outcome)
    {
        _baseline = _ => outcome;

        await RunAsync();
        Assert.Equal(1, _withdrawals);

        // The removal takes several runs, and a check without an answer must not interrupt it.
        _baseline = _ => new RuntimeCellIngressBaselinePolicyUnavailable(Cell);
        await RunAsync();
        Assert.Equal(2, _withdrawals);
    }

    [Fact]
    public async Task Clear_answer_for_another_endpoint_is_not_hidden()
    {
        _endpoints.Add(
            _endpoint with
            {
                RuntimeCellId = new string('e', 24),
                ResourceDeploymentId = new string('f', 24),
                KubernetesNamespace = "runtime-b",
            });
        _baseline = cell => cell == Cell
            ? new RuntimeCellIngressBaselinePolicyUnavailable(cell)
            : new RuntimeCellIngressBaselineNamespaceOwnershipConflict(cell);

        await RunAsync();

        Assert.Equal(1, _withdrawals);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("not attested")]
    public async Task Target_that_must_not_be_used_withdraws_the_gateway_at_once(string reason)
    {
        var target = Target();
        _target = reason switch
        {
            "removed" => new DeploymentTargetLookupError(new DeploymentTargetNotFound(target.Id)),
            "disabled" => target with { Enabled = false },
            _ => target with
            {
                NetworkPolicy = target.NetworkPolicy with { Readiness = NetworkPolicyReadiness.EnforcementRequired },
            },
        };

        await RunAsync();

        Assert.Equal(1, _withdrawals);
    }

    private Task RunAsync()
    {
        var resources = new PrivateAccessGatewayResources(
            new NoClients(),
            (_, _) => Task.FromResult(_target),
            (request, _) => Task.FromResult(_baseline(request.RuntimeCellId)),
            _grace);
        var current = new PersistedGateway(_identity, new string('a', 64), _time.UtcNow.AddDays(20), _endpoints);
        return new PrivateAccessGatewayReconciler(
            _ => Task.FromResult<IReadOnlyList<PrivateAccessGatewayDesiredState>>(
                [new PrivateAccessGatewayDesiredState(_identity.TenantId, _identity.DeploymentTargetId, _endpoints)]),
            _ => Task.FromResult<IReadOnlyList<PersistedGateway>>([current]),
            (_, _) => Task.FromResult(true),
            (_, _) => Task.FromResult(true),
            resources.EnsureAsync,
            (
                _, _,
                _) => throw new InvalidOperationException(),
            (
                _, _,
                _) =>
            {
                _withdrawals++;
                return Task.FromResult<DeletePrivateAccessGatewayOutcome>(new PrivateAccessGatewayCleanupPending());
            },
            Options.Create(
                new PrivateAccessBrokerOptions
                {
                    Enabled = true,
                    GatewayImage = "test/gateway:1",
                    BrokerUri = "https://broker.example",
                    BrokerAddresses = ["192.0.2.8"],
                }),
            _time,
            new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
                TimeProvider.System,
                NullLogger<PrivateAccessGatewayReconciler>.Instance),
            NullLogger<PrivateAccessGatewayReconciler>.Instance).RunAsync(CancellationToken.None);
    }

    private static DeploymentTargetLookupDto Target() => new(
        new string('b', 24),
        "Target",
        "cluster-a",
        "Kubernetes",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            DeploymentTargetNetworkDestinationsDto.None),
        1,
        true,
        true,
        false,
        "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));

    private sealed class ManualTime : TimeProvider
    {
        private long _seconds;

        public DateTime UtcNow => GetUtcNow().UtcDateTime;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero)
            .AddSeconds(_seconds);

        public void Advance(int seconds) => _seconds += seconds;
    }

    private sealed class NoClients : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string id, CancellationToken ct = default) =>
            throw new InvalidOperationException("No Kubernetes in this test.");

        public Task<IKubernetes> GetForCleanupAsync(string id, CancellationToken ct = default) => GetAsync(id, ct);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken ct = default) => GetAsync("", ct);
    }
}
