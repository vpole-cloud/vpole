// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Runtime;
using Xunit;
using PersistedGateway = Pole.Features.PrivateAccess.Contracts.PrivateAccessGatewayRegistration;

namespace Pole.Features.PrivateAccess.Tests;

public sealed class PrivateAccessGatewayReconcilerTests
{
    [Fact]
    public async Task MissingIdentitySecret_ReservesNextGenerationBeforeKubernetesRotation()
    {
        var tenantId = new string('a', 24);
        var targetId = new string('b', 24);
        var identity = new PrivateAccessGatewayIdentity(
            tenantId,
            targetId,
            PrivateAccessGatewayIds.StableId(tenantId, targetId),
            1,
            1);
        var endpoint = new PrivateAccessGatewayEndpointSnapshot(
            new string('c', 24),
            new string('d', 24),
            new string('e', 24),
            "runtime-a",
            "database",
            5432,
            5432);
        var expiry = DateTime.UtcNow.AddDays(20);
        var current = new PersistedGateway(identity, new string('a', 64), expiry, [endpoint]);
        var ensures = new List<(long Generation, bool HasCandidate)>();
        var saved = new List<(PrivateAccessGatewayIdentity Identity, string Pin)>();
        var reconciler = new PrivateAccessGatewayReconciler(
            _ => Task.FromResult<IReadOnlyList<PrivateAccessGatewayDesiredState>>(
                [new PrivateAccessGatewayDesiredState(tenantId, targetId, [endpoint])]),
            _ => Task.FromResult<IReadOnlyList<PersistedGateway>>([current]),
            (request, _) =>
            {
                saved.Add((request.Identity, request.CertificateSha256Pin));
                return Task.FromResult(true);
            },
            (_, _) => throw new InvalidOperationException("Gateway is still desired."),
            (
                candidate, _,
                _, pfx,
                _) =>
            {
                ensures.Add((candidate.Generation, pfx is { Length: > 0 }));
                if (candidate.Generation == 2)
                    Assert.Equal(2, Assert.Single(saved).Identity.Generation);
                var pin = candidate.Generation == 1 ? new string('b', 64) : CertificatePin(pfx!);
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(
                    new PrivateAccessGatewayReady(pin, new DateTimeOffset(expiry)));
            },
            (
                _, _,
                _) => throw new InvalidOperationException("No endpoint should be deleted."),
            (
                _, _,
                _) => throw new InvalidOperationException("Gateway is still desired."),
            Options.Create(
                new PrivateAccessBrokerOptions
                {
                    Enabled = true,
                    GatewayImage = "test/gateway:1",
                    BrokerUri = "https://broker.example",
                    BrokerAddresses = ["192.0.2.8"],
                }),
            TimeProvider.System,
            new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
                TimeProvider.System,
                NullLogger<PrivateAccessGatewayReconciler>.Instance),
            NullLogger<PrivateAccessGatewayReconciler>.Instance);

        await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal([(1L, true), (2L, true)], ensures);
        Assert.Equal(2, saved.Count);
        var registration = saved[0];
        Assert.Equal(2, registration.Identity.Generation);
        Assert.Equal(2, registration.Identity.Revision);
        Assert.Equal(registration.Pin, saved[1].Pin);
    }

    [Fact]
    public async Task NewGateway_ReservesCleanupRecordBeforeProvisioning()
    {
        var tenantId = new string('a', 24);
        var targetId = new string('b', 24);
        var endpoint = new PrivateAccessGatewayEndpointSnapshot(
            "redis",
            new string('c', 24),
            new string('d', 24),
            "runtime-a",
            "redis",
            6379,
            6379);
        var reserved = false;
        var reconciler = new PrivateAccessGatewayReconciler(
            _ => Task.FromResult<IReadOnlyList<PrivateAccessGatewayDesiredState>>(
                [new PrivateAccessGatewayDesiredState(tenantId, targetId, [endpoint])]),
            _ => Task.FromResult<IReadOnlyList<PersistedGateway>>([]),
            (request, _) =>
            {
                Assert.Equal(64, request.CertificateSha256Pin.Length);
                Assert.Equal(endpoint, Assert.Single(request.Endpoints));
                reserved = true;
                return Task.FromResult(true);
            },
            (_, _) => throw new InvalidOperationException(),
            (
                _, _,
                _, pfx,
                _) =>
            {
                Assert.True(reserved);
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(
                    new PrivateAccessGatewayReady(CertificatePin(pfx!), DateTimeOffset.UtcNow.AddDays(30)));
            },
            (
                _, _,
                _) => throw new InvalidOperationException(),
            (
                _, _,
                _) => throw new InvalidOperationException(),
            Options.Create(
                new PrivateAccessBrokerOptions
                {
                    Enabled = true,
                    GatewayImage = "test/gateway:1",
                    BrokerUri = "https://broker.example",
                    BrokerAddresses = ["192.0.2.8"],
                }),
            TimeProvider.System,
            new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
                TimeProvider.System,
                NullLogger<PrivateAccessGatewayReconciler>.Instance),
            NullLogger<PrivateAccessGatewayReconciler>.Instance);

        await reconciler.RunAsync(CancellationToken.None);

        Assert.True(reserved);
    }

    [Fact]
    public async Task UnavailableTarget_WithdrawsExistingGatewayEvenWithActiveGrant()
    {
        var tenantId = new string('a', 24);
        var targetId = new string('b', 24);
        var identity = new PrivateAccessGatewayIdentity(
            tenantId,
            targetId,
            PrivateAccessGatewayIds.StableId(tenantId, targetId),
            1,
            1);
        var endpoint = new PrivateAccessGatewayEndpointSnapshot(
            "redis",
            new string('c', 24),
            new string('d', 24),
            "runtime-a",
            "redis",
            6379,
            6379);
        var current = new PersistedGateway(identity, new string('a', 64), DateTime.UtcNow.AddDays(20), [endpoint]);
        var deleted = false;
        var removed = false;
        var reconciler = new PrivateAccessGatewayReconciler(
            _ => Task.FromResult<IReadOnlyList<PrivateAccessGatewayDesiredState>>(
                [new PrivateAccessGatewayDesiredState(tenantId, targetId, [endpoint])]),
            _ => Task.FromResult<IReadOnlyList<PersistedGateway>>([current]),
            (request, _) => throw new InvalidOperationException(),
            (_, _) =>
            {
                Assert.True(deleted);
                removed = true;
                return Task.FromResult(true);
            },
            (
                _, _,
                _, _,
                _) => Task.FromResult<EnsurePrivateAccessGatewayOutcome>(new PrivateAccessGatewayTargetUnavailable()),
            (
                _, _,
                _) => throw new InvalidOperationException(),
            (
                _, routes,
                _) =>
            {
                Assert.Equal(endpoint.EndpointId, Assert.Single(routes).EndpointId);
                deleted = true;
                return Task.FromResult<DeletePrivateAccessGatewayOutcome>(new PrivateAccessGatewayDeleted());
            },
            Options.Create(
                new PrivateAccessBrokerOptions
                {
                    Enabled = true,
                    GatewayImage = "test/gateway:1",
                    BrokerUri = "https://broker.example",
                    BrokerAddresses = ["192.0.2.8"],
                }),
            TimeProvider.System,
            new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
                TimeProvider.System,
                NullLogger<PrivateAccessGatewayReconciler>.Instance),
            NullLogger<PrivateAccessGatewayReconciler>.Instance);

        await reconciler.RunAsync(CancellationToken.None);

        Assert.True(removed);
    }

    [Fact]
    public async Task FailedEndpointInventoryWrite_DoesNotProvisionOrOrphanNewPolicy()
    {
        var tenantId = new string('a', 24);
        var targetId = new string('b', 24);
        var identity = new PrivateAccessGatewayIdentity(
            tenantId,
            targetId,
            PrivateAccessGatewayIds.StableId(tenantId, targetId),
            1,
            1);
        var first = new PrivateAccessGatewayEndpointSnapshot(
            "redis",
            new string('c', 24),
            new string('d', 24),
            "runtime-a",
            "redis-a",
            6379,
            6379);
        var second = first with
        {
            ResourceDeploymentId = new string('e', 24),
            ServiceName = "redis-b",
        };
        var expiry = DateTime.UtcNow.AddDays(20);
        var current = new PersistedGateway(identity, new string('a', 64), expiry, [first]);
        IReadOnlyList<PrivateAccessGatewayEndpointSnapshot> desiredEndpoints = [first, second];
        var ensured = new List<IReadOnlyList<PrivateAccessGatewayEndpoint>>();
        var reconciler = new PrivateAccessGatewayReconciler(
            _ => Task.FromResult<IReadOnlyList<PrivateAccessGatewayDesiredState>>(
                [new PrivateAccessGatewayDesiredState(tenantId, targetId, desiredEndpoints)]),
            _ => Task.FromResult<IReadOnlyList<PersistedGateway>>([current]),
            (request, _) => Task.FromResult(request.Endpoints.Count == 1),
            (_, _) => throw new InvalidOperationException(),
            (
                _, routes,
                _, _,
                _) =>
            {
                ensured.Add(routes);
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(
                    new PrivateAccessGatewayReady(current.CertificateSha256Pin, new DateTimeOffset(expiry)));
            },
            (
                _, _,
                _) => throw new InvalidOperationException(),
            (
                _, _,
                _) => throw new InvalidOperationException(),
            Options.Create(
                new PrivateAccessBrokerOptions
                {
                    Enabled = true,
                    GatewayImage = "test/gateway:1",
                    BrokerUri = "https://broker.example",
                    BrokerAddresses = ["192.0.2.8"],
                }),
            TimeProvider.System,
            new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
                TimeProvider.System,
                NullLogger<PrivateAccessGatewayReconciler>.Instance),
            NullLogger<PrivateAccessGatewayReconciler>.Instance);

        await reconciler.RunAsync(CancellationToken.None);
        Assert.Empty(ensured);

        desiredEndpoints = [first];
        await reconciler.RunAsync(CancellationToken.None);
        Assert.Equal("redis-a", Assert.Single(Assert.Single(ensured)).ServiceName);
    }

    [Fact]
    public async Task StalledTarget_DoesNotKeepOtherTargetsWaiting()
    {
        var stalled = new string('b', 24);
        var stalledStates = Enumerable.Range(0, 5).Select(index => State(index, stalled)).ToArray();
        var revoked = Gateway(9, new string('c', 24));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconciler = Reconciler(
            stalledStates,
            [revoked],
            ensure: async (identity, _) =>
            {
                await release.Task;
                return new PrivateAccessGatewayTargetUnavailable();
            },
            delete: identity =>
            {
                if (identity == revoked.Identity)
                    withdrawn.TrySetResult();
            });

        var pass = reconciler.RunAsync(CancellationToken.None);

        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pass.IsCompleted);
        release.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StalledGateway_DoesNotKeepOtherTenantsOfTheTargetWaiting_AndDoesOneThingAtATime()
    {
        var targetId = new string('b', 24);
        var release = new TaskCompletionSource<DeletePrivateAccessGatewayOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var ensured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new ConcurrentQueue<string>();
        // The first tenant has a removal, which goes first, and an ensure.
        var reconciler = Reconciler(
            [State(1, targetId, Endpoint(6379)), State(2, targetId)],
            [Gateway(1, targetId, [Endpoint(5432)])],
            ensure: (identity, _) =>
            {
                if (identity.TenantId == TenantId(2))
                    ensured.SetResult();
                else
                    steps.Enqueue("ensure");
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(new PrivateAccessGatewayCredentialMissing());
            },
            delete: _ => steps.Enqueue("unexpected"),
            deleteEndpointAsync: async () =>
            {
                steps.Enqueue("removal starts");
                var outcome = await release.Task;
                steps.Enqueue("removal ends");
                return outcome;
            });

        var pass = reconciler.RunAsync(CancellationToken.None);

        await ensured.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pass.IsCompleted);
        release.SetResult(new PrivateAccessGatewayDeleted());
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["removal starts", "removal ends", "ensure"], steps);
    }

    [Fact]
    public async Task TenantsWithANewRemovalOfAccess_ComeFirst_AndEachRemovesBeforeItEnsures()
    {
        var targetId = new string('b', 24);
        var kept = Endpoint(6379);
        var stale = Endpoint(5432);
        // Many gateways, because the order of new items is random. Tenants 0 to 3 only have an ensure, 4 to 7 also have a
        // stale endpoint, and 8 to 11 only have a withdrawal.
        var states = Enumerable.Range(0, 8).Select(index => State(index, targetId, kept)).ToArray();
        var registered = Enumerable.Range(4, 8)
            .Select(index => Gateway(index, targetId, index < 8 ? [stale, kept] : [kept]))
            .ToArray();
        var steps = new List<(string Step, string TenantId)>();
        var reconciler = Reconciler(
            states,
            registered,
            ensure: (identity, _) =>
            {
                steps.Add(("ensure", identity.TenantId));
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(new PrivateAccessGatewayCredentialMissing());
            },
            delete: identity => steps.Add(("withdraw", identity.TenantId)),
            deleteEndpoint: (identity, port) =>
            {
                Assert.Equal(5432, port);
                steps.Add(("stale", identity.TenantId));
                return new PrivateAccessGatewayDeleted();
            });

        await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal(16, steps.Count);
        var onlyEnsured = Enumerable.Range(0, 4).Select(TenantId).ToHashSet();
        Assert.Equal(onlyEnsured, steps.Skip(12).Select(step => step.TenantId).ToHashSet());
        Assert.Equal(4, steps.Count(step => step.Step == "withdraw"));
        foreach (var tenantId in Enumerable.Range(4, 4).Select(TenantId))
            Assert.Equal(["stale", "ensure"], steps.Where(step => step.TenantId == tenantId).Select(step => step.Step));
    }

    [Fact]
    public async Task RemovalThatFillsEveryPass_LeavesRoomForTheEnsuresOnTheTarget()
    {
        var targetId = new string('b', 24);
        var clock = new ManualClock();
        var pass = new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
            clock,
            NullLogger<PrivateAccessGatewayReconciler>.Instance);
        var steps = new List<string>();

        for (var index = 0; index < 4; index++)
        {
            steps.Add("pass");
            // The service creates the reconciler again for every pass.
            await Reconciler(
                    [State(1, targetId), State(2, targetId, Endpoint(6379))],
                    [Gateway(2, targetId, [Endpoint(5432)])],
                    ensure: (identity, _) =>
                    {
                        steps.Add(identity.TenantId == TenantId(1) ? "ensure" : "unexpected");
                        return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(
                            new PrivateAccessGatewayCredentialMissing());
                    },
                    delete: _ => steps.Add("unexpected"),
                    deleteEndpoint: (_, _) =>
                    {
                        steps.Add("stale");
                        clock.Advance(KubernetesTargetPass<PrivateAccessGatewayReconciler>.TargetStartLimit);
                        return new PrivateAccessGatewayCleanupPending();
                    },
                    pass: pass)
                .RunAsync(CancellationToken.None);
        }

        Assert.Equal(["pass", "stale"], steps.Take(2));
        Assert.Contains("ensure", steps);
        Assert.DoesNotContain("unexpected", steps);
    }

    [Fact]
    public async Task EnsureWhoseTurnComesBeforeTheRemoval_RemovesTheStaleEndpointsItself()
    {
        var targetId = new string('b', 24);
        var clock = new ManualClock();
        var pass = new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
            clock,
            NullLogger<PrivateAccessGatewayReconciler>.Instance);
        var steps = new List<string>();
        var reconciler = Reconciler(
            [State(1, targetId, Endpoint(6379))],
            [Gateway(1, targetId, [Endpoint(5432)])],
            ensure: (_, _) =>
            {
                steps.Add("ensure");
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(new PrivateAccessGatewayCredentialMissing());
            },
            delete: _ => steps.Add("unexpected"),
            deleteEndpoint: (_, _) =>
            {
                steps.Add("stale");
                if (steps.Count > 1)
                    return new PrivateAccessGatewayDeleted();
                // The first removal fills its pass, so the ensure is next.
                clock.Advance(KubernetesTargetPass<PrivateAccessGatewayReconciler>.TargetStartLimit);
                return new PrivateAccessGatewayCleanupPending();
            },
            pass: pass);

        await reconciler.RunAsync(CancellationToken.None);
        await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal(["stale", "stale", "ensure"], steps);
    }

    [Fact]
    public void OrderOfThePasses_OutlivesTheReconciler()
    {
        var services = new ServiceCollection();
        services.AddPrivateAccessRuntime(new ConfigurationBuilder().Build());

        Assert.Equal(
            ServiceLifetime.Singleton,
            Assert.Single(
                    services,
                    service => service.ServiceType == typeof(KubernetesTargetPass<PrivateAccessGatewayReconciler>))
                .Lifetime);
    }

    [Fact]
    public async Task GatewayWithAStaleEndpointThatIsStillThere_IsNotEnsured()
    {
        var targetId = new string('b', 24);
        var ensured = false;
        var reconciler = Reconciler(
            [State(1, targetId, Endpoint(6379))],
            [Gateway(1, targetId, [Endpoint(5432)])],
            ensure: (_, _) =>
            {
                ensured = true;
                return Task.FromResult<EnsurePrivateAccessGatewayOutcome>(new PrivateAccessGatewayCredentialMissing());
            },
            delete: _ => { },
            deleteEndpoint: (_, _) => new PrivateAccessGatewayCleanupPending());

        await reconciler.RunAsync(CancellationToken.None);

        Assert.False(ensured);
    }

    private static PrivateAccessGatewayReconciler Reconciler(
        IReadOnlyList<PrivateAccessGatewayDesiredState> desired,
        IReadOnlyList<PersistedGateway> registered,
        Func<PrivateAccessGatewayIdentity, CancellationToken, Task<EnsurePrivateAccessGatewayOutcome>> ensure,
        Action<PrivateAccessGatewayIdentity> delete,
        Func<PrivateAccessGatewayIdentity, int, DeletePrivateAccessGatewayOutcome>? deleteEndpoint = null,
        Func<Task<DeletePrivateAccessGatewayOutcome>>? deleteEndpointAsync = null,
        KubernetesTargetPass<PrivateAccessGatewayReconciler>? pass = null) => new(
        _ => Task.FromResult(desired),
        _ => Task.FromResult(registered),
        (_, _) => Task.FromResult(true),
        (_, _) => Task.FromResult(true),
        (
            identity, _,
            _, _,
            ct) => ensure(identity, ct),
        (
            identity, endpoint,
            _) => deleteEndpointAsync?.Invoke() ??
        Task.FromResult(deleteEndpoint!(identity, endpoint.ServicePort.Value)),
        (
            identity, _,
            _) =>
        {
            delete(identity);
            return Task.FromResult<DeletePrivateAccessGatewayOutcome>(new PrivateAccessGatewayDeleted());
        },
        Options.Create(
            new PrivateAccessBrokerOptions
            {
                Enabled = true,
                GatewayImage = "test/gateway:1",
                BrokerUri = "https://broker.example",
                BrokerAddresses = ["192.0.2.8"],
            }),
        TimeProvider.System,
        pass ?? new KubernetesTargetPass<PrivateAccessGatewayReconciler>(
            TimeProvider.System,
            NullLogger<PrivateAccessGatewayReconciler>.Instance),
        NullLogger<PrivateAccessGatewayReconciler>.Instance);

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    private static string TenantId(int index) => index.ToString("x24");

    private static PrivateAccessGatewayDesiredState State(
        int tenant,
        string targetId,
        PrivateAccessGatewayEndpointSnapshot? endpoint = null) => new(
        TenantId(tenant),
        targetId,
        [endpoint ?? Endpoint(6379)]);

    private static PersistedGateway Gateway(
        int tenant,
        string targetId,
        IReadOnlyList<PrivateAccessGatewayEndpointSnapshot>? endpoints = null) => new(
        new PrivateAccessGatewayIdentity(
            TenantId(tenant),
            targetId,
            PrivateAccessGatewayIds.StableId(TenantId(tenant), targetId),
            1,
            1),
        new string('a', 64),
        DateTime.UtcNow.AddDays(20),
        endpoints ?? [Endpoint(6379)]);

    private static PrivateAccessGatewayEndpointSnapshot Endpoint(int port) => new(
        $"endpoint-{port}",
        new string('c', 24),
        new string('d', 24),
        "runtime-a",
        "service",
        port,
        port);

    private static string CertificatePin(byte[] pfx)
    {
        using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
    }
}
