// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Hangfire;
using Hangfire.Storage;
using k8s.Models;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Infrastructure;

/// <summary>One instance, its buckets and a fake target cluster behind the real adapter collaborators.</summary>
/// <remarks>
/// Custom resources are created without status, as on a real API server. Nothing plays the SeaweedFS
/// operator on its own: a test calls <see cref="Reconcile" /> or <see cref="CompleteFinalizers" /> where the
/// operator would act.
/// </remarks>
internal sealed class SeaweedFSKubernetesScenario : IDisposable
{
    public const string Namespace = "cell";
    public const string SeaweedApi = "seaweed.seaweedfs.com/v1";
    public const string CnpgApi = "postgresql.cnpg.io/v1";
    public const string OperatorFinalizer = "seaweed.seaweedfs.com/finalizer";

    /// <summary>The SeaweedFS operator's resources, with the kinds its CRDs serve.</summary>
    public static readonly IReadOnlyDictionary<string, string> SeaweedKinds = new Dictionary<string, string>
    {
        ["seaweeds"] = "Seaweed",
        ["buckets"] = "Bucket",
        ["s3identities"] = "S3Identity",
        ["s3credentials"] = "S3Credentials",
        ["s3policies"] = "S3Policy",
        ["s3policybindings"] = "S3PolicyBinding",
        ["adminscripts"] = "AdminScript",
    };

    public static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public SeaweedFSKubernetesScenario(
        SeaweedFSMode mode = SeaweedFSMode.SingleNode,
        SeaweedFSMetadata? metadata = null)
    {
        Instance = SeaweedFSFactory.Create(
            Id(),
            "media",
            Id(),
            new(
                mode,
                new(10, Id()),
                metadata ?? (mode == SeaweedFSMode.SingleNode
                    ? new EmbeddedSeaweedFSMetadata()
                    : new DedicatedPostgresSeaweedFSMetadata())),
            ImmutableHashSet<string>.Empty,
            Id(),
            new(1, 1, 1, 1));
        Deployment = new ResourceDeploymentReconciliationSnapshot(
            Id(),
            Instance.TenantId,
            SeaweedFSResourceDeployment.ResourceType,
            Instance.Id,
            Instance.ResourceGroupId,
            Id(),
            Id(),
            1,
            1,
            3,
            Now,
            new ResourceDeploymentResolvedPlacementSnapshot(
                Id(),
                1,
                Namespace,
                null,
                new ResourceDeploymentStorageConfiguration(Instance.Spec.Storage.StorageProfileId, "fast"),
                new ResourceDeploymentComputeConfiguration(
                    Id(),
                    "target",
                    "Small",
                    new ResourceDeploymentComputeResourceValues(100, 128),
                    new ResourceDeploymentComputeResourceValues(200, 256),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [],
                    [],
                    [],
                    null)));
        Api = RegisterOperators(new FakeKubernetesApi().AddNamespace(Namespace));
        Api.Seed(
            new V1StorageClass
            {
                Metadata = new V1ObjectMeta { Name = "fast" }, Provisioner = "test", ReclaimPolicy = "Delete"
            });
        Clients.Add(Deployment.Placement.DeploymentTargetId, Api);
        Client = Api.CreateClient();
    }

    public FakeKubernetesApi Api { get; }
    public FakeKubernetesClientProvider Clients { get; } = new();
    public k8s.Kubernetes Client { get; }

    /// <summary>Resources whose objects the operator protects with a finalizer when it reconciles them.</summary>
    public HashSet<string> Finalized { get; } = [];

    /// <summary>Resources the operator does not report ready.</summary>
    public HashSet<string> NotReady { get; } = [];

    /// <summary>The access key the operator reports for bucket credentials.</summary>
    public string ReportedAccessKey { get; set; } = "bucket-access";

    /// <summary>Requests that change state, in arrival order.</summary>
    public IEnumerable<FakeKubernetesRequest> Writes =>
        Api.Requests.Where(request => request.Verb is not ("get" or "list" or "watch"));

    public SeaweedFSService Instance { get; set; }
    public ResourceDeploymentReconciliationSnapshot Deployment { get; set; }
    public List<SeaweedFSBucket> Buckets { get; } = [];
    public TestClock Clock { get; } = new() { Now = new DateTimeOffset(Now) };
    public List<ResourceIngressPolicyRequest> IngressRequests { get; } = [];

    public Func<ResourceIngressPolicyRequest, ReconcileResourceIngressPolicyOutcome> Ingress { get; set; }
        = _ => new ResourceIngressPolicyApplied();

    public ReadManagedSecretOutcome AdminSecret { get; set; } = new ManagedSecretValues(
        Id(),
        "admin",
        ManagedSecretKubernetesType.Opaque,
        1,
        ImmutableDictionary<string, string>.Empty.Add("accessKey", "admin-access").Add("secretKey", "admin-secret"));

    public Func<EnsurePostgresManagedDatabaseOutcome> Metadata { get; set; } = () =>
        throw new InvalidOperationException("Metadata must not be requested.");

    public string Name => "sw-" + Instance.Id;
    public ResourceDeploymentReconciliationContext Context => new(Deployment);

    public SeaweedFSClusterManifestOptions Options => SeaweedFSDeploymentAdapter.Options(Instance, Deployment);

    public SeaweedFSCustomObjects Objects =>
        new(Client, Namespace, Options.Identity.ToDictionary(), Deployment.DesiredGeneration);

    public SeaweedFSIngress IngressPolicies =>
        new((request, _) =>
        {
            IngressRequests.Add(request);
            return Task.FromResult(Ingress(request));
        });

    public SeaweedFSBucketReconciler Reconciler =>
        new(
            (_, _) => Task.FromResult<EnsureManagedSecretProjectionOutcome>(
                new SecretProjectionReference(Id(), "projected-secret", 1)),
            (_, _) => Task.FromResult<ReadManagedSecretKeyOutcome>(new ManagedSecretKey("bucket-access")),
            new SeaweedFSBucketOperations(
                new LockOnlyStorage(),
                (
                    _, _,
                    id, _) => Task.FromResult(Buckets.SingleOrDefault(bucket => bucket.Id == id))));

    public SeaweedFSDeploymentAdapter Adapter =>
        new(
            LoadInstance,
            (
                _, _,
                _) => Task.FromResult<IReadOnlyList<SeaweedFSBucket>>(Buckets),
            (
                _, _,
                _) => Task.FromResult(AdminSecret),
            (_, _) => Task.FromResult(Metadata()),
            Clients,
            Reconciler,
            IngressPolicies,
            Microsoft.Extensions.Options.Options.Create(
                new SeaweedFSSettings
                {
                    DeletionRetention = TimeSpan.FromDays(7), NativeCleanupTimeout = TimeSpan.FromHours(1)
                }),
            Clock);

    public static string Id() => ObjectId.GenerateNewId().ToString();

    /// <summary>Registers the custom resources of the SeaweedFS and CloudNativePG operators.</summary>
    public static FakeKubernetesApi RegisterOperators(FakeKubernetesApi api)
    {
        foreach (var (plural, kind) in SeaweedKinds)
            api.RegisterCustomResource("seaweed.seaweedfs.com", "v1", plural, kind);
        return api.RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");
    }

    public void SetReclaimPolicy(string? reclaimPolicy) => Api.Modify<V1StorageClass>(
        null,
        "fast",
        storageClass => storageClass.ReclaimPolicy = reclaimPolicy);

    public Task<SeaweedFSService?> LoadInstance(
        string tenantId,
        string id,
        CancellationToken ct) => Task.FromResult(tenantId == Instance.TenantId && id == Instance.Id ? Instance : null);

    public SeaweedFSBucket AddBucket(SeaweedFSLifecycle? lifecycle = null)
    {
        var bucket = SeaweedFSBucket.Create(Instance.TenantId, Instance.Id, "assets-" + Buckets.Count, Id()) with
        {
            Lifecycle = lifecycle ?? new ActiveSeaweedFSLifecycle()
        };
        Buckets.Add(bucket);
        return bucket;
    }

    /// <summary>The retention job has moved the instance and its buckets to purge with this deadline.</summary>
    public void StartPurge(DateTime deadline)
    {
        var purging = new PurgingSeaweedFSLifecycle(deadline.AddDays(-7), deadline);
        Instance = Instance with { Lifecycle = purging };
        for (var index = 0; index < Buckets.Count; index++)
            Buckets[index] = Buckets[index] with { Lifecycle = purging };
    }

    /// <summary>Stores an object carrying the full deployment identity, optionally with one label replaced.</summary>
    public JsonObject AddOwned(
        string plural,
        string name,
        string? foreignLabel = null,
        Action<JsonObject>? configure = null)
    {
        var labels = new JsonObject();
        foreach (var (key, value) in Options.Identity.ToDictionary())
            labels[key] = key == foreignLabel ? "foreign" : value;
        var metadata = new JsonObject { ["name"] = name, ["labels"] = labels };
        if (NamespaceOf(plural) is { } ns)
            metadata["namespace"] = ns;
        var (apiVersion, kind) = TypeOf(plural);
        var document = new JsonObject { ["apiVersion"] = apiVersion, ["kind"] = kind, ["metadata"] = metadata };
        configure?.Invoke(document);
        return Api.Seed(document);
    }

    /// <summary>The Deployment that the operator creates for the S3 gateway, without a rollout strategy.</summary>
    public void AddGatewayDeployment(bool foreign = false)
    {
        var labels = Options.Identity.ToDictionary();
        if (foreign)
            labels["vpole.cloud/resource-deployment-id"] = "foreign";
        Api.Seed(
            new V1Deployment
            {
                Metadata = new V1ObjectMeta { Name = $"{Name}-s3", NamespaceProperty = Namespace },
                Spec = new V1DeploymentSpec
                {
                    Replicas = 3,
                    Selector = new V1LabelSelector { MatchLabels = labels },
                    Template = new V1PodTemplateSpec
                    {
                        Metadata = new V1ObjectMeta { Labels = labels },
                        Spec = new V1PodSpec
                        {
                            Containers =
                                [new V1Container { Name = "s3", Image = SeaweedFSClusterManifests.SeaweedImage }]
                        },
                    },
                },
            });
    }

    public JsonObject? Get(string plural, string name) => Api.Get(
        TypeOf(plural).ApiVersion,
        plural,
        NamespaceOf(plural),
        name);

    public bool Has(string plural, string name) => Get(plural, name) is not null;

    public string[] Names(string plural) => Api.List(TypeOf(plural).ApiVersion, plural, NamespaceOf(plural))
        .Select(item => (string)item["metadata"]!["name"]!)
        .ToArray();

    public JsonObject? Modify(
        string plural,
        string name,
        Action<JsonObject> change) => Api.Modify(TypeOf(plural).ApiVersion, plural, NamespaceOf(plural), name, change);

    /// <summary>
    /// Repeats an adapter operation until it succeeds, letting the operators reconcile between
    /// attempts unless <paramref name="reconcile" /> is false. Every failure must be retryable.
    /// </summary>
    public async Task ConvergeAsync(
        Func<ResourceDeploymentReconciliationContext, CancellationToken, Task<ResourceDeploymentAdapterResult>>
            operation,
        bool reconcile = true)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = await operation(Context, CancellationToken.None);
            if (result is ResourceDeploymentAdapterResult.Succeeded)
                return;
            Assert.True(Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result).Retryable);
            if (reconcile)
                Reconcile();
        }

        throw new Xunit.Sdk.XunitException("The operation never succeeded.");
    }

    /// <summary>
    /// The operators observe every object they own: they add their finalizer to resources in
    /// <see cref="Finalized" /> and report each SeaweedFS object at its current generation.
    /// </summary>
    public void Reconcile()
    {
        foreach (var plural in SeaweedKinds.Keys.Append("clusters"))
        foreach (var name in Names(plural))
            Modify(
                plural,
                name,
                item =>
                {
                    var metadata = item["metadata"]!.AsObject();
                    if (Finalized.Contains(plural) && metadata["deletionTimestamp"] is null &&
                        metadata["finalizers"] is not JsonArray { Count: > 0 })
                        metadata["finalizers"] = new JsonArray(OperatorFinalizer);
                    if (plural == "clusters")
                        return;
                    var status = item["status"] as JsonObject ?? new JsonObject();
                    status["observedGeneration"] = metadata["generation"]!.DeepClone();
                    status["conditions"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "Ready", ["status"] = NotReady.Contains(plural) ? "False" : "True"
                        });
                    if (plural == "s3credentials")
                        status["accessKey"] = ReportedAccessKey;
                    item["status"] = status;
                });
    }

    /// <summary>The operator finishes every pending deletion of the resource.</summary>
    public void CompleteFinalizers(string plural)
    {
        foreach (var item in Api.List(TypeOf(plural).ApiVersion, plural, NamespaceOf(plural)))
            if (item["metadata"]!["deletionTimestamp"] is not null)
                Api.Modify(
                    TypeOf(plural).ApiVersion,
                    plural,
                    NamespaceOf(plural),
                    (string)item["metadata"]!["name"]!,
                    stored => stored["metadata"]!.AsObject().Remove("finalizers"));
    }

    public string ReadSecret(string name, string key) =>
        Encoding.UTF8.GetString(Api.Get<V1Secret>(Namespace, name)!.Data[key]);

    public void Dispose()
    {
        Client.Dispose();
        Clients.Dispose();
    }

    private static string? NamespaceOf(string plural) => plural == "persistentvolumes" ? null : Namespace;

    private static (string ApiVersion, string Kind) TypeOf(string plural) => plural switch
    {
        "clusters" => (CnpgApi, "Cluster"),
        "pods" => ("v1", "Pod"),
        "secrets" => ("v1", "Secret"),
        "persistentvolumeclaims" => ("v1", "PersistentVolumeClaim"),
        "persistentvolumes" => ("v1", "PersistentVolume"),
        _ => (SeaweedApi, SeaweedKinds[plural]),
    };

    internal sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Grants every distributed lock; the Mongo lock itself is proven by the integration suite.</summary>
    private sealed class LockOnlyStorage : JobStorage
    {
        public override IMonitoringApi GetMonitoringApi() => throw new NotSupportedException();
        public override IStorageConnection GetConnection() => DispatchProxy.Create<IStorageConnection, Connection>();

        public class Connection : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
            {
                nameof(IStorageConnection.AcquireDistributedLock) => new MemoryStream(),
                nameof(IDisposable.Dispose) => null,
                _ => throw new NotSupportedException(method.Name)
            };
        }
    }
}
