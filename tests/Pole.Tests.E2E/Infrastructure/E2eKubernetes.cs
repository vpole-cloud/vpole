// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Testing;
using Pole.Testing.Kubernetes;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>Where the E2E suite deploys workloads.</summary>
public enum E2eKubernetesMode
{
    /// <summary>Fake clusters served in the test process; workloads never run.</summary>
    Stub,

    /// <summary>The Kubernetes lab, with Harbor, BuildKit and running workloads.</summary>
    Lab,
}

/// <summary>
/// The clusters behind one E2E run. Both modes describe their targets as a <see cref="KubernetesLabState"/>,
/// so the fixture and tests use the same targets, kubeconfigs and clients in either mode.
/// </summary>
internal sealed class E2eKubernetes : IAsyncDisposable
{
    public const string ModeEnvironmentVariable = "POLE_E2E_KUBERNETES";

    private static readonly (string Key, string[] Capabilities)[] StubTargets =
    [
        ("default", ["api", "cert-manager", "cnpg", "dns", "ingress", "monitoring", "multi-cluster", "storage", "topology"]),
        ("workload-a", ["api", "dns", "ingress", "monitoring", "multi-cluster", "storage"]),
        ("workload-b", ["api", "dns", "ingress", "monitoring", "multi-cluster", "storage"]),
    ];

    private readonly IReadOnlyDictionary<string, FakeKubernetesServer> _servers;

    private E2eKubernetes(
        E2eKubernetesMode mode,
        SelectedKubernetesLab selection,
        IReadOnlyDictionary<string, FakeKubernetesServer> servers)
    {
        Mode = mode;
        Selection = selection;
        _servers = servers;
    }

    public E2eKubernetesMode Mode { get; }

    public SelectedKubernetesLab Selection { get; }

    /// <summary>Reads <see cref="ModeEnvironmentVariable"/>; the default is <see cref="E2eKubernetesMode.Stub"/>.</summary>
    public static E2eKubernetesMode ResolveMode() =>
        Environment.GetEnvironmentVariable(ModeEnvironmentVariable)?.Trim().ToLowerInvariant() switch
        {
            null or "" or "stub" => E2eKubernetesMode.Stub,
            "lab" => E2eKubernetesMode.Lab,
            var other => throw new InvalidOperationException(
                $"{ModeEnvironmentVariable} must be 'stub' or 'lab', but is '{other}'."),
        };

    public static async Task<E2eKubernetes> StartAsync(string scratchDirectory, CancellationToken cancellationToken)
    {
        var mode = ResolveMode();
        if (mode == E2eKubernetesMode.Lab)
            return new E2eKubernetes(mode, KubernetesLabSelection.RequireSelection(), new Dictionary<string, FakeKubernetesServer>());

        var directory = Path.Combine(scratchDirectory, "kubernetes");
        Directory.CreateDirectory(directory);
        var servers = new Dictionary<string, FakeKubernetesServer>(StringComparer.Ordinal);
        var targets = new List<KubernetesLabTarget>();
        try
        {
            foreach (var (key, capabilities) in StubTargets)
            {
                var server = await FakeKubernetesServer.StartAsync(CreateCluster(capabilities), cancellationToken);
                servers[key] = server;
                var context = $"pole-stub-{key}";
                var kubeconfigPath = Path.Combine(directory, $"{key}.yaml");
                await File.WriteAllTextAsync(kubeconfigPath, server.Kubeconfig(context), cancellationToken);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(kubeconfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                targets.Add(
                    new KubernetesLabTarget(
                        key,
                        context,
                        kubeconfigPath,
                        context,
                        "kubectl",
                        "local-path",
                        $"{key}.apps.localhost",
                        capabilities.ToHashSet(StringComparer.Ordinal),
                        new KubernetesLabIngress(new Uri("http://127.0.0.1:9"), new Uri("https://127.0.0.1:9"))));
            }
        }
        catch
        {
            foreach (var server in servers.Values)
                await server.DisposeAsync();
            throw;
        }

        var state = KubernetesLabState.Create(
            "stub",
            targets,
            new KubernetesLabRuntime("in-process", false, null, null, false),
            new KubernetesLabRegistry("", "", ""));
        return new E2eKubernetes(mode, new SelectedKubernetesLab(state, state.GetRequiredTarget("default")), servers);
    }

    /// <summary>The fake cluster behind a stub target.</summary>
    public FakeKubernetesServer StubServer(string key) => _servers.TryGetValue(key, out var server)
        ? server
        : throw new InvalidOperationException($"No stub Kubernetes target '{key}' is running in {Mode} mode.");

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers.Values)
            await server.DisposeAsync();
    }

    /// <summary>A fake cluster with what the lab provides before Pole deploys anything.</summary>
    private static FakeKubernetesApi CreateCluster(IReadOnlyCollection<string> capabilities)
    {
        var api = new FakeKubernetesApi();
        foreach (var name in new[] { "default", "kube-system", "kube-public", "kube-node-lease" })
            api.AddNamespace(name);
        api.Seed(
            new V1EndpointSlice
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "kubernetes",
                    NamespaceProperty = "default",
                    Labels = new Dictionary<string, string> { ["kubernetes.io/service-name"] = "kubernetes" },
                },
                AddressType = "IPv4",
                Endpoints = [new V1Endpoint { Addresses = ["192.0.2.10"] }],
                Ports = [new Discoveryv1EndpointPort { Name = "https", Port = 6443, Protocol = "TCP" }],
            });
        api.Seed(
            new V1Node
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "fake-node",
                    Labels = new Dictionary<string, string>
                    {
                        ["kubernetes.io/hostname"] = "fake-node",
                        ["kubernetes.io/os"] = "linux",
                        ["topology.kubernetes.io/zone"] = "zone-a",
                    },
                },
                Status = new V1NodeStatus
                {
                    Conditions = [new V1NodeCondition { Type = "Ready", Status = "True" }],
                    NodeInfo = new V1NodeSystemInfo { KubeletVersion = "v1.35.0-fake", OperatingSystem = "linux", Architecture = "amd64" },
                    Allocatable = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("8"), ["memory"] = new("16Gi"), ["pods"] = new("110") },
                    Capacity = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("8"), ["memory"] = new("16Gi"), ["pods"] = new("110") },
                },
            });
        api.Seed(
            new V1StorageClass
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "local-path",
                    Annotations = new Dictionary<string, string> { ["storageclass.kubernetes.io/is-default-class"] = "true" },
                },
                Provisioner = "rancher.io/local-path",
                ReclaimPolicy = "Delete",
                VolumeBindingMode = "WaitForFirstConsumer",
            });
        api.Seed(
            new V1IngressClass
            {
                Metadata = new V1ObjectMeta { Name = "traefik" },
                Spec = new V1IngressClassSpec { Controller = "traefik.io/ingress-controller" },
            });
        if (capabilities.Contains("monitoring"))
            api.RegisterCustomResource("monitoring.coreos.com", "v1", "servicemonitors", "ServiceMonitor");
        if (capabilities.Contains("cnpg"))
        {
            api.AddNamespace("pole-lab-cnpg");
            api.RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster")
                .RegisterCustomResource("postgresql.cnpg.io", "v1", "backups", "Backup")
                .RegisterCustomResource("postgresql.cnpg.io", "v1", "scheduledbackups", "ScheduledBackup");
        }

        return api.SimulateControllers(ContainerReady, ContainerLog);
    }

    /// <summary>What the images the suite deploys write at startup; the nginx image reports its entrypoint steps.</summary>
    private static string? ContainerLog(V1Container container) =>
        container.Image?.Contains("nginx", StringComparison.Ordinal) == true
            ? "/docker-entrypoint.sh: /docker-entrypoint.d/ is not empty, will attempt to perform configuration\n" +
            "/docker-entrypoint.sh: Configuration complete; ready for start up\n" +
            "nginx: [notice] 1#1: start worker processes\n"
            : null;

    /// <summary>
    /// How the images the suite deploys answer their readiness probes: the nginx image serves only its index
    /// page, so any other HTTP path fails as it does in the lab; the suite's own images answer their probes.
    /// </summary>
    private static bool ContainerReady(V1Container container) =>
        container.Image?.Contains("nginx", StringComparison.Ordinal) != true ||
        container.ReadinessProbe?.HttpGet?.Path is null or "/" or "/index.html";
}
