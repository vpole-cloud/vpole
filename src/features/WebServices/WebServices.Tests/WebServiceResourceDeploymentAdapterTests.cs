// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using k8s.Models;
using Pole.Features.ContainerRegistries.Contracts;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Shared.Models;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Testing.Kubernetes;
using Xunit;
using Xunit.Sdk;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceResourceDeploymentAdapterTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private const string ResourceGroupId = "507f1f77bcf86cd799439013";
    private const string IsolationScopeId = "507f1f77bcf86cd799439014";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string ReleaseId = "507f1f77bcf86cd799439018";
    private const string KubernetesNamespace = "exact-target-namespace";

    private static readonly DateTime NowUtc = new(2026, 7, 29, 14, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_rejects_unavailable_or_pending_Secret_reference_before_any_native_workload_write(
        bool pending)
    {
        var webService = CreateWebService();
        webService = webService with
        {
            Spec = webService.Spec with
            {
                Config = webService.Spec.Config with
                {
                    SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                        "APPLICATION_TOKEN",
                        new SecretEnvironmentReference("secret", "token")),
                },
            },
        };
        var reader = new RecordingReader(webService);
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            (_, _) => throw new InvalidOperationException(
                "Unresolved references must not reach policy or workload writes."),
            EmptyConnectionReferences,
            (request, _) =>
            {
                Assert.Equal(TenantId, request.TenantId);
                Assert.Equal(ResourceId, request.ConsumerId);
                Assert.Equal(DeploymentId, request.DeploymentId);
                Assert.Equal("token", Assert.Single(request.References).Key);
                return Task.FromResult<EnsureConsumerSecretProjectionsOutcome>(
                    pending
                        ? new ConsumerSecretProjectionPending("secret")
                        : new ConsumerSecretReferenceUnavailable(
                            "secret",
                            ConsumerSecretReferenceError.SecretBindingUnavailable));
            },
            (_, _) => throw new InvalidOperationException("Unresolved references must not be hashed."),
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));
        var result = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(
            await subject.ApplyAsync(CreateContext(includeIngress: true)));
        Assert.Equal(pending ? "SecretProjectionPending" : "SecretConfigurationUnavailable", result.FailureCode);
        Assert.Empty(api.Requests);
    }

    private static Task<ResolveResourceConnectionReferencesOutcome> EmptyConnectionReferences(
        ResolveResourceConnectionReferencesRequest request,
        CancellationToken ct) =>
        Task.FromResult<ResolveResourceConnectionReferencesOutcome>(new ResolvedResourceConnectionValues([]));

    private static Task<EnsureConsumerSecretProjectionsOutcome> EmptySecretReferences(
        EnsureConsumerSecretProjectionsRequest request,
        CancellationToken ct) =>
        Task.FromResult<EnsureConsumerSecretProjectionsOutcome>(new ConsumerSecretProjectionKeys([]));

    private static Task<ComputeConsumerConfigurationHashOutcome> FixedHash(
        ConsumerConfigurationHashRequest request,
        CancellationToken ct) =>
        Task.FromResult<ComputeConsumerConfigurationHashOutcome>(new ConsumerConfigurationHash("hash"));

    private static Task<IReadOnlyList<EffectiveTelemetryDestination>> NoTelemetry(
        LoadEffectiveTelemetryDestinationsRequest request,
        CancellationToken ct) => Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>([]);

    private static Task<LookupDeploymentTargetOutcome> LookupTarget(string id, CancellationToken ct) =>
        LookupTarget(id, DeploymentTargetNetworkDestinationsDto.None);

    private static Task<LookupDeploymentTargetOutcome>
        LookupTarget(string id, DeploymentTargetNetworkDestinationsDto destinations) => Task.FromResult(
        new LookupDeploymentTargetOutcome(
            new DeploymentTargetLookupDto(
                id,
                "Target",
                "cluster",
                "InCluster",
                1,
                new DeploymentTargetWorkloadConfigurationLookupDto(
                    1,
                    null,
                    new DeploymentTargetNetworkSourcesDto(
                        ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
                    destinations),
                1,
                true,
                true,
                false,
                "Healthy",
                "target",
                new DeploymentTargetNetworkPolicyDto(
                    NetworkPolicyEnforcementStatus.Supported,
                    NetworkPolicyReadiness.EnforcementAttested,
                    NetworkPolicyReason.OperatorAttestedSupported,
                    DateTime.UnixEpoch,
                    NetworkPolicyEvidenceSource.OperatorAttestation,
                    OverrideEnabled: false,
                    EnforcedFromPodStart: false))));

    [Fact]
    public async Task Apply_retries_later_without_a_native_write_when_the_values_cannot_be_hashed()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();

        var result = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(
            await HashingAdapter(
                    WithConfiguration(["PLAIN"], []),
                    kubernetes,
                    (_, _) => Task.FromResult<ComputeConsumerConfigurationHashOutcome>(
                        new ConsumerConfigurationHashUnavailable()))
                .ApplyAsync(CreateContext(includeIngress: true)));

        Assert.Equal("ConfigurationHashUnavailable", result.FailureCode);
        Assert.True(result.Retryable);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Apply_needs_no_hash_without_environment_variables_and_Secret_references()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(
            await HashingAdapter(
                    WithConfiguration([], []),
                    kubernetes,
                    (_, _) => throw new InvalidOperationException("Nothing to hash."))
                .ApplyAsync(CreateContext(includeIngress: true)));

        Assert.DoesNotContain(
            "vpole.cloud/configuration-hash",
            Assert.Single(api.List<V1Deployment>(KubernetesNamespace)).Spec.Template.Metadata.Annotations.Keys);
    }

    [Fact]
    public async Task Apply_hashes_plain_and_Secret_values_and_writes_the_environment_in_a_fixed_order()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        ConsumerConfigurationHashRequest? hashed = null;
        var names = Enumerable.Range(0, 20).Select(index => $"SECRET_{index:D2}").ToArray();

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(
            await HashingAdapter(
                    WithConfiguration(["PLAIN"], names),
                    kubernetes,
                    (request, _) =>
                    {
                        hashed = request;
                        return FixedHash(request, default);
                    })
                .ApplyAsync(CreateContext(includeIngress: true)));

        var template = Assert.Single(api.List<V1Deployment>(KubernetesNamespace)).Spec.Template;
        Assert.Equal("hash", template.Metadata.Annotations["vpole.cloud/configuration-hash"]);
        Assert.Equal(
            [
                .. names,
                WorkloadTelemetryIdentity.ServiceNameVariable,
                WorkloadTelemetryIdentity.ResourceAttributesVariable,
            ],
            Assert.Single(template.Spec.Containers).Env.Select(item => item.Name));
        Assert.NotNull(hashed);
        Assert.Equal((TenantId, ResourceId), (hashed.TenantId, hashed.ConsumerId));
        Assert.Equal(["PLAIN"], hashed.Values.Keys);
        Assert.Equal(names, hashed.SecretKeys.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("token", hashed.SecretKeys["SECRET_00"].SourceKey);
    }

    private static WebService WithConfiguration(string[] plain, string[] secrets)
    {
        var service = CreateWebService();
        return service with
        {
            Spec = service.Spec with
            {
                Config = service.Spec.Config with
                {
                    EnvironmentVariables = plain.ToImmutableDictionary(name => name, _ => "value"),
                    SecretEnvironmentReferences = secrets.ToImmutableDictionary(
                        name => name,
                        _ => new SecretEnvironmentReference("secret", "token")),
                },
            },
        };
    }

    private static WebServiceResourceDeploymentAdapter HashingAdapter(
        WebService service,
        k8s.IKubernetes kubernetes,
        ComputeConsumerConfigurationHash hash)
    {
        var reader = new RecordingReader(service);
        return new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            (request, _) => Task.FromResult<EnsureConsumerSecretProjectionsOutcome>(
                new ConsumerSecretProjectionKeys(
                [
                    .. request.References
                        .Distinct()
                        .Select(reference => new ConsumerSecretProjectionKey(
                            reference.SecretId,
                            reference.Key,
                            "native",
                            reference.Key,
                            AppliedVersion: 3)),
                ])),
            hash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));
    }

    [Theory]
    [InlineData("0", "TCP")]
    [InlineData("65536", "TCP")]
    [InlineData("8080", "UDP")]
    public async Task Apply_RejectsInvalidPublicIngressTargetPort(string targetPort, string protocol)
    {
        var reader = new RecordingReader(CreateWebService(targetPort, protocol));
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            (_, _) => throw new InvalidOperationException("Invalid ports must not reach the policy writer."),
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: true));

        var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("PublicIngressTargetPortUnavailable", failure.FailureCode);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Egress_OpensTheCollectorOnlyWithATelemetryDestination(bool hasDestination)
    {
        using var kubernetes = CreateApi().CreateClient();
        var asked = new List<LoadEffectiveTelemetryDestinationsRequest>();
        var subject = TelemetryAdapter(
            kubernetes,
            LookupTarget,
            (request, _) =>
            {
                asked.Add(request);
                EffectiveTelemetryDelivery delivery = hasDestination
                    ? new TelemetryDelivered(
                        "destination",
                        new DeliveredTelemetrySignals(true, false, false),
                        TelemetryDeliverySource.Resource)
                    : new TelemetryOptedOut();
                return Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>(
                [
                    new EffectiveTelemetryDestination(Assert.Single(request.Resources), ResourceGroupId, delivery),
                ]);
            });

        var rules = await subject.ResolveEgressAsync(CreateContext(includeIngress: true));

        Assert.Equal(hasDestination ? ["telemetry/collector"] : [], rules.OptionalDestinations);
        Assert.Empty(rules.RequiredDestinations);
        var request = Assert.Single(asked);
        Assert.Equal((TenantId, ResourceId), (request.TenantId, Assert.Single(request.Resources).ResourceId));
    }

    [Fact]
    public async Task Apply_sends_OTLP_to_the_configured_collector_also_without_a_telemetry_destination()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var destinations = new DeploymentTargetNetworkDestinationsDto(
            ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                "telemetry/collector",
                new DeploymentTargetPodNetworkDestinationDto(
                    "monitoring",
                    ImmutableDictionary<string, string>.Empty.Add("app.kubernetes.io/component", "receiver"),
                    [4317, 4318])));

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(
            await TelemetryAdapter(kubernetes, (id, _) => LookupTarget(id, destinations), NoTelemetry)
                .ApplyAsync(CreateContext(includeIngress: true)));

        var environment = Assert
            .Single(Assert.Single(api.List<V1Deployment>(KubernetesNamespace)).Spec.Template.Spec.Containers)
            .Env
            .ToDictionary(item => item.Name, item => item.Value);
        Assert.Equal("http://vpole-telemetry-receiver.monitoring.svc:4318", environment["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        Assert.Equal($"x-vpole-deployment={DeploymentId}", environment["OTEL_EXPORTER_OTLP_HEADERS"]);
    }

    /// <summary>Without the variables of the collector, the pods would restart.</summary>
    [Fact]
    public async Task Apply_without_an_answer_about_the_cluster_writes_no_deployment()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();

        var result = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(
            await TelemetryAdapter(
                    kubernetes,
                    (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                        new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
                    NoTelemetry)
                .ApplyAsync(CreateContext(includeIngress: true)));

        Assert.True(result.Retryable);
        Assert.Empty(api.List<V1Deployment>(KubernetesNamespace));
    }

    private static WebServiceResourceDeploymentAdapter TelemetryAdapter(
        k8s.IKubernetes kubernetes,
        LookupDeploymentTarget lookupTarget,
        LoadEffectiveTelemetryDestinations loadTelemetryDestinations)
    {
        var reader = new RecordingReader(CreateWebService());
        return new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            lookupTarget,
            loadTelemetryDestinations,
            Options.Create(new NetworkPolicyWaitOptions()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Egress_FollowsTheInternetAccessOfTheRelease(bool internetAccess)
    {
        var webService = CreateWebService();
        var reader = new RecordingReader(
            webService with { Spec = webService.Spec with { InternetAccess = internetAccess } });
        using var kubernetes = CreateApi().CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            (_, _) => Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied()),
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var rules = await subject.ResolveEgressAsync(CreateContext(includeIngress: true));

        Assert.Equal(ResourceEgressRules.None with { InternetAccess = internetAccess }, rules);
        Assert.Equal([(TenantId, ResourceId, DeploymentId, 1L, 1L)], reader.ApplyRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(9464)]
    public async Task MetricsPort_FollowsTheSettingOfTheRelease(int? port)
    {
        var service = CreateWebService();
        var metrics = port is { } number ? new WebServiceMetrics(number, WebServiceMetrics.DefaultPath) : null;
        using var kubernetes = CreateApi().CreateClient();
        var subject = HashingAdapter(
            service with { Spec = service.Spec with { Metrics = metrics } },
            kubernetes,
            FixedHash);

        var ports = await subject.ResolveMetricsPortsAsync(CreateContext(includeIngress: false));

        Assert.Equal(port is null ? [] : [port.Value], ports.Select(item => item.Value));
    }

    [Fact]
    public async Task Apply_UsesContextClientNamespaceAndResolvedIngress()
    {
        var webService = CreateWebService();
        var reader = new RecordingReader(webService);
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied());
        }

        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));
        var context = CreateContext(includeIngress: true);

        var result = await subject.ApplyAsync(context);

        var succeeded = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Equal(
            ["api.example.test", "www.api.example.test"],
            succeeded.Endpoints.Select(endpoint => endpoint.Host));
        Assert.All(
            succeeded.Endpoints,
            endpoint =>
            {
                Assert.Equal("Ingress", endpoint.Kind);
                Assert.Equal(443, endpoint.Port);
                Assert.Equal("https", endpoint.Scheme);
            });
        Assert.Equal(["web-public", "web-http01"], policyRequests.Select(request => request.Purpose));
        Assert.Equal([8080], policyRequests[0].AllowedTcpPorts.Select(port => port.Value));
        Assert.Equal([8089], policyRequests[1].AllowedTcpPorts.Select(port => port.Value));
        Assert.Equal([(TenantId, ResourceId, DeploymentId, 1L, 1L)], reader.ApplyRequests);
        Assert.Equal(6, api.Requests.Count);
        Assert.Equal(2, api.Requests.Count(request => request.Is("get", "horizontalpodautoscalers")));
        Assert.DoesNotContain(api.Requests, request => request.Is("delete", "horizontalpodautoscalers"));
        Assert.All(
            api.Requests,
            request => Assert.Contains($"/namespaces/{KubernetesNamespace}/", request.Path, StringComparison.Ordinal));

        using var ingress = JsonDocument.Parse(
            Assert.Single(api.Requests, request => request.Is("create", "ingresses")).Body!);
        var root = ingress.RootElement;
        Assert.Equal(KubernetesNamespace, root.GetProperty("metadata").GetProperty("namespace").GetString());
        Assert.Equal("nginx-private", root.GetProperty("spec").GetProperty("ingressClassName").GetString());
        Assert.Equal(
            "pole-private-issuer",
            root.GetProperty("metadata")
                .GetProperty("annotations")
                .GetProperty("cert-manager.io/cluster-issuer")
                .GetString());

        using var deployment = JsonDocument.Parse(
            Assert.Single(api.Requests, request => request.Is("create", "deployments")).Body!);
        var annotations = deployment.RootElement.GetProperty("metadata").GetProperty("annotations");
        var labels = deployment.RootElement.GetProperty("metadata").GetProperty("labels");
        Assert.Equal(DeploymentId, labels.GetProperty("vpole.cloud/resource-deployment-id").GetString());
        Assert.Equal(RuntimeCellId, labels.GetProperty("vpole.cloud/runtime-cell-id").GetString());
        Assert.Equal(TargetId, labels.GetProperty("vpole.cloud/deployment-target-id").GetString());
        Assert.Equal("1", annotations.GetProperty("vpole.cloud/deployment-generation").GetString());
        var resources = deployment.RootElement
            .GetProperty("spec")
            .GetProperty("template")
            .GetProperty("spec")
            .GetProperty("containers")[0]
            .GetProperty("resources");
        Assert.Equal("250m", resources.GetProperty("requests").GetProperty("cpu").GetString());
        Assert.Equal("1", resources.GetProperty("limits").GetProperty("cpu").GetString());
    }

    [Fact]
    public async Task Apply_PublicServiceWithoutResolvedIngress_FailsBeforeKubernetes()
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: false));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("IngressConfigurationMissing", failed.FailureCode);
        Assert.False(failed.Retryable);
        Assert.Equal([(TenantId, ResourceId, DeploymentId, 1L, 1L)], reader.ApplyRequests);
        Assert.Empty(reader.DeleteRequests);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Apply_PrivateServiceDeletesOwnedIngressAndReconcilesDenyTombstone()
    {
        var webService = CreateWebService() with
        {
            Exposure = WebServiceExposure.Create(),
        };
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied());
        }

        var reader = new RecordingReader(webService);
        var api = CreateApi();
        SeedOwnedIngress(api);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: false));

        var succeeded = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Empty(succeeded.Endpoints);
        Assert.Equal(2, policyRequests.Count);
        Assert.All(policyRequests, request => Assert.Empty(request.AllowedTcpPorts));
        Assert.Contains(
            api.Requests,
            request => request.Is("delete", "ingresses", WebServiceInKubernetes.BuildIngressName(webService.Name)));
    }

    [Fact]
    public async Task Apply_PrivateSupersededGenerationDoesNotDeleteIngress()
    {
        var webService = CreateWebService() with
        {
            Exposure = WebServiceExposure.Create(),
        };
        var reader = new RecordingReader(webService) { CurrentGeneration = 2 };
        var api = CreateApi();
        SeedOwnedIngress(api);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: false));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("DeploymentGenerationSuperseded", failed.FailureCode);
        Assert.True(failed.Retryable);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Apply_PublicSupersededGenerationDoesNotCreateIngress()
    {
        var reader = new RecordingReader(CreateWebService()) { CurrentGeneration = 2 };
        var api = CreateApi();
        SeedOwnedIngress(api);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: true));

        Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.DoesNotContain(api.Requests, request => request.Path.EndsWith("/ingresses", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Apply_PublicGenerationSupersededDuringIngressReadDoesNotReplaceIngress()
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        SeedOwnedIngress(api);
        var read = api.Gate(request => request.Is("get", "ingresses", "web-api-ing"));
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var applyTask = subject.ApplyAsync(CreateContext(includeIngress: true));
        await read.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        reader.CurrentGeneration = 2;
        read.Release();
        var result = await applyTask;

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("DeploymentGenerationSuperseded", failed.FailureCode);
        Assert.DoesNotContain(api.Requests, request => request.Is("update", "ingresses", "web-api-ing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_PublicGenerationSupersededAfterIngressWriteDeletesOnlyReturnedIdentity(bool replace)
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        if (replace)
            SeedOwnedIngress(api);
        var write = api.Gate(
            request => request.Is(replace ? "update" : "create", "ingresses"),
            FakeKubernetesGatePoint.AfterHandling);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var applyTask = subject.ApplyAsync(CreateContext(includeIngress: true));
        await write.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        var written = api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing")!;
        reader.CurrentGeneration = 2;
        write.Release();
        var result = await applyTask;

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("DeploymentGenerationSuperseded", failed.FailureCode);
        var deletion = Assert.Single(api.Requests, request => request.Is("delete", "ingresses", "web-api-ing"));
        AssertIngressDeletePreconditions(deletion, written.Metadata.Uid, written.Metadata.ResourceVersion);
        Assert.Equal(HttpStatusCode.OK, deletion.ResponseStatus);
        Assert.Null(api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_PublicStaleWriteDoesNotDeleteChangedOrRemovedIngress(bool removedBeforeCompensation)
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        var write = api.Gate(request => request.Is("create", "ingresses"), FakeKubernetesGatePoint.AfterHandling);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var applyTask = subject.ApplyAsync(CreateContext(includeIngress: true));
        await write.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        var written = api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing")!;
        reader.CurrentGeneration = 2;
        // The next generation changes or removes the ingress before the stale write is compensated.
        if (removedBeforeCompensation)
            api.Delete<V1Ingress>(KubernetesNamespace, "web-api-ing");
        else
            api.Modify<V1Ingress>(
                KubernetesNamespace,
                "web-api-ing",
                ingress => ingress.Metadata.Annotations["vpole.cloud/deployment-generation"] = "2");
        write.Release();
        var result = await applyTask;

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("DeploymentGenerationSuperseded", failed.FailureCode);
        var deletion = Assert.Single(api.Requests, request => request.Is("delete", "ingresses", "web-api-ing"));
        AssertIngressDeletePreconditions(deletion, written.Metadata.Uid, written.Metadata.ResourceVersion);
        Assert.Equal(
            removedBeforeCompensation ? HttpStatusCode.NotFound : HttpStatusCode.Conflict,
            deletion.ResponseStatus);
        Assert.Equal(!removedBeforeCompensation, api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing") is not null);
    }

    [Fact]
    public async Task Apply_PublicStaleWriteWithoutReturnedIdentityNeverDeletesIngress()
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        var write = api.Gate(request => request.Is("create", "ingresses"));
        // A real API server always returns the identity; this guards the compensation against a response without it.
        api.Respond(
            request => request.Is("create", "ingresses"),
            HttpStatusCode.Created,
            JsonSerializer.Serialize(new { metadata = new { name = "web-api-ing" } }));
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var applyTask = subject.ApplyAsync(CreateContext(includeIngress: true));
        await write.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        reader.CurrentGeneration = 2;
        write.Release();
        var result = await applyTask;

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("DeploymentGenerationSuperseded", failed.FailureCode);
        Assert.DoesNotContain(api.Requests, request => request.Is("delete", "ingresses", "web-api-ing"));
    }

    [Fact]
    public async Task Apply_PublicPolicySourceFailureStillAttemptsHttp01RevocationBeforeWorkloadApply()
    {
        var webService = CreateWebService();
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(
                request.Purpose is "web-public"
                    ? new ResourceIngressPolicySourceUnavailable()
                    : new ResourceIngressPolicyApplied());
        }

        var reader = new RecordingReader(webService);
        var api = CreateApi();
        SeedOwnedIngress(api);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: true));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("PublicIngressSourceUnavailable", failed.FailureCode);
        Assert.Equal(2, policyRequests.Count);
        Assert.Equal("web-http01", policyRequests[1].Purpose);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Apply_PrivateRevokesPublicExposureBeforeRegistryCredentialFailure()
    {
        var webService = CreateWebService() with
        {
            Exposure = WebServiceExposure.Create(),
            Spec = CreateWebService().Spec with
            {
                Image = new ImageInfo("registry.example.test", "pole/api", "1.0", "registry-pull"),
            },
        };
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied());
        }

        var reader = new RecordingReader(webService);
        var api = CreateApi();
        SeedOwnedIngress(api);
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnavailableRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeIngress: false));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("RegistryCredentialUnavailable", failed.FailureCode);
        Assert.Equal(2, policyRequests.Count);
        Assert.All(policyRequests, request => Assert.Empty(request.AllowedTcpPorts));
        Assert.Contains(
            api.Requests,
            request => request.Is("delete", "ingresses", WebServiceInKubernetes.BuildIngressName(webService.Name)));
    }

    [Fact]
    public async Task Delete_removes_the_applied_objects_from_the_persisted_namespace()
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var context = CreateContext(includeIngress: true);
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await subject.ApplyAsync(context));
        Assert.NotNull(api.Get<V1ConfigMap>(KubernetesNamespace, "web-api-config"));
        Assert.NotNull(api.Get<V1Deployment>(KubernetesNamespace, "web-api"));
        Assert.NotNull(api.Get<V1Service>(KubernetesNamespace, "web-api-svc"));
        Assert.NotNull(api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing"));

        var result = await subject.DeleteAsync(context);

        var succeeded = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Empty(succeeded.Endpoints);
        Assert.Equal([(TenantId, ResourceId)], reader.DeleteRequests);
        Assert.Null(api.Get<V1ConfigMap>(KubernetesNamespace, "web-api-config"));
        Assert.Null(api.Get<V1Deployment>(KubernetesNamespace, "web-api"));
        Assert.Null(api.Get<V1Service>(KubernetesNamespace, "web-api-svc"));
        Assert.Null(api.Get<V1Ingress>(KubernetesNamespace, "web-api-ing"));
        Assert.All(
            api.Requests,
            request => Assert.Contains($"/namespaces/{KubernetesNamespace}/", request.Path, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Object_of_another_owner_is_reported_and_tried_again()
    {
        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));
        var context = CreateContext(includeIngress: true);
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await subject.ApplyAsync(context));
        api.Modify<V1Service>(
            KubernetesNamespace,
            "web-api-svc",
            service => service.Metadata.Labels["vpole.cloud/resource-id"] = "foreign");

        foreach (var result in new[] { await subject.ApplyAsync(context), await subject.DeleteAsync(context) })
        {
            var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
            Assert.Equal("KubernetesOwnershipConflict", failure.FailureCode);
            Assert.True(failure.Retryable);
        }
    }

    [Fact]
    public async Task Delete_AttemptsBothPolicyClearsWhenTheFirstWriteFails()
    {
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(
                request.Purpose is "web-public"
                    ? new ResourceIngressPolicyUnavailable()
                    : new ResourceIngressPolicyApplied());
        }

        var reader = new RecordingReader(CreateWebService());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.DeleteAsync(CreateContext(includeIngress: true));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("IngressPolicyReconciliationFailed", failed.FailureCode);
        Assert.Equal(["web-public", "web-http01"], policyRequests.Select(request => request.Purpose));
    }

    [Fact]
    public async Task Delete_MissingLogicalResourceStillWritesPolicyTombstones()
    {
        var reader = new RecordingReader(CreateWebService()) { MissingLogicalResource = true };
        var policyRequests = new List<ResourceIngressPolicyRequest>();

        Task<ReconcileResourceIngressPolicyOutcome> ApplyPolicy(
            ResourceIngressPolicyRequest request,
            CancellationToken cancellationToken = default)
        {
            policyRequests.Add(request);
            return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(
                request.Purpose is "web-public"
                    ? new ResourceIngressPolicySourceUnavailable()
                    : new ResourceIngressPolicyApplied());
        }

        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            ApplyPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.DeleteAsync(CreateContext(includeIngress: false));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("PublicIngressSourceUnavailable", failed.FailureCode);
        Assert.True(failed.Retryable);
        Assert.Equal(["web-public", "web-http01"], policyRequests.Select(request => request.Purpose));
        Assert.All(policyRequests, request => Assert.Empty(request.AllowedTcpPorts));
        Assert.Empty(api.Requests);
        Assert.Empty(reader.DeleteRequests);
    }

    [Theory]
    [InlineData("My App")]
    [InlineData("api_v1")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("api\n")]
    [InlineData("api.v1")]
    [InlineData("1api")]
    public async Task Apply_of_a_stored_service_with_an_invalid_name_fails_for_good_without_a_request(string name)
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();

        var result = await NamedAdapter(name, kubernetes).ApplyAsync(CreateContext(includeIngress: true));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("WebServiceNameInvalid", failed.FailureCode);
        Assert.False(failed.Retryable);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("My App")]
    [InlineData("api_v1")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("api\n")]
    [InlineData("api\n.v1")]
    public async Task Delete_of_a_stored_service_whose_name_Kubernetes_refuses_succeeds_without_a_request(string name)
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();

        var result = await NamedAdapter(name, kubernetes).DeleteAsync(CreateContext(includeIngress: true));

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Empty(api.Requests);
    }

    /// <summary>Kubernetes accepts at least the ConfigMap of these names, so an earlier apply can have created it.</summary>
    [Theory]
    [InlineData("1api")]
    [InlineData("api.v1")]
    [InlineData("api-")]
    public async Task Delete_of_a_stored_service_with_an_invalid_name_removes_what_Kubernetes_accepted(string name)
    {
        var api = CreateApi();
        api.Seed(
            new V1ConfigMap
            {
                Metadata = new V1ObjectMeta
                {
                    Name = $"web-{name}-config",
                    NamespaceProperty = KubernetesNamespace,
                    Labels = new Dictionary<string, string>(
                        new WorkloadIdentityLabels(
                            TenantId,
                            ResourceGroupId,
                            IsolationScopeId,
                            RuntimeCellId,
                            TargetId,
                            "WebService",
                            ResourceId,
                            DeploymentId).ToDictionary()),
                },
            });
        using var kubernetes = api.CreateClient();

        var result = await NamedAdapter(name, kubernetes).DeleteAsync(CreateContext(includeIngress: true));

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Null(api.Get<V1ConfigMap>(KubernetesNamespace, $"web-{name}-config"));
    }

    [Theory]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, false, true)]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, true, false)]
    // The policy may never take effect there, so the pods would wait forever.
    [InlineData(NetworkPolicyReadiness.IsolationNotEnforced, false, false)]
    public async Task Pods_wait_for_their_policy_unless_the_cluster_needs_no_wait(
        NetworkPolicyReadiness readiness,
        bool enforcedFromPodStart,
        bool waits)
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var adapter = NamedAdapter(
            "orders",
            kubernetes,
            async (id, ct) =>
            {
                var target = Assert.IsType<DeploymentTargetLookupDto>((await LookupTarget(id, ct)).Value);
                return target with
                {
                    NetworkPolicy = target.NetworkPolicy with
                    {
                        Readiness = readiness,
                        EnforcedFromPodStart = enforcedFromPodStart,
                    },
                };
            });

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(
            await adapter.ApplyAsync(CreateContext(includeIngress: true)));

        var pod = Assert.Single(api.List<V1Deployment>(KubernetesNamespace)).Spec.Template.Spec;
        Assert.Equal(
            waits ? ["registry.example.test/busybox"] : [],
            (pod.InitContainers ?? []).Select(container => container.Image));
    }

    private static WebServiceResourceDeploymentAdapter NamedAdapter(
        string name,
        k8s.IKubernetes kubernetes,
        LookupDeploymentTarget? lookupTarget = null)
    {
        var reader = new RecordingReader(CreateWebService() with { Name = name });
        return new WebServiceResourceDeploymentAdapter(
            reader.LoadSnapshot,
            reader.LoadById,
            reader.LoadExactDeployment,
            UnexpectedRegistryAccess,
            new FixedKubernetesClientProvider(kubernetes),
            SuccessfulPolicy,
            EmptyConnectionReferences,
            EmptySecretReferences,
            FixedHash,
            lookupTarget ?? LookupTarget,
            NoTelemetry,
            Options.Create(new NetworkPolicyWaitOptions { Image = "registry.example.test/busybox" }));
    }

    private static ResourceDeploymentReconciliationContext CreateContext(bool includeIngress)
    {
        var placement = new ResourceDeploymentResolvedPlacementSnapshot(
            TargetId,
            TargetWorkloadConfigurationRevision: 1,
            KubernetesNamespace,
            includeIngress
                ? new ResourceDeploymentIngressConfiguration(
                    "nginx-private",
                    "pole-private-issuer",
                    "example.test",
                    ["api.example.test", "www.api.example.test"])
                : null,
            Storage: null,
            WebServiceTestData.ComputeForTarget(TargetId));
        var deployment = new ResourceDeploymentReconciliationSnapshot(
            DeploymentId,
            TenantId,
            WebServiceResourceDeployment.ResourceType,
            ResourceId,
            ResourceGroupId,
            IsolationScopeId,
            RuntimeCellId,
            ResourceRevision: 1,
            FixedReplicas: 2,
            DesiredGeneration: 1,
            UpdatedAtUtc: NowUtc,
            Placement: placement);
        return new ResourceDeploymentReconciliationContext(deployment);
    }

    private static WebService CreateWebService(string targetPort = "8080", string protocol = "TCP") =>
        WebServiceFactory.Create(
            name: "api",
            tenantId: TenantId,
            resourceGroupId: ResourceGroupId,
            isolationScopeId: IsolationScopeId,
            spec: new WebServiceSpec(
                new ImageInfo("registry.example.test", "pole/api", "1.0", SecretName: null),
                Config: new WebServiceConfig
                {
                    EnvironmentVariables = ImmutableDictionary<string, string>.Empty,
                    PortMappings = [new PortMapping(80, targetPort, protocol, "http")],
                    ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
                    SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
                },
                Autoscaling: null,
                Probes: new ProbeSpec(
                    WebServiceTestData.HttpCheck("/health", "8080"),
                    WebServiceTestData.HttpCheck("/health", "8080"),
                    WebServiceTestData.HttpCheck("/health", "8080")),
                InternetAccess: false,
                Metrics: null,
                Command: null,
                Args: null,
                UserId: null),
            exposure: WebServiceExposure.Create(WebServiceExposureMode.Public),
            options: WebServiceFactory.DefaultOptions with
            {
                Id = ResourceId,
            });

    private static void AssertIngressDeletePreconditions(
        FakeKubernetesRequest request,
        string uid,
        string resourceVersion)
    {
        var preconditions = request.Json!["preconditions"]!;
        Assert.Equal(uid, preconditions["uid"]!.GetValue<string>());
        Assert.Equal(resourceVersion, preconditions["resourceVersion"]!.GetValue<string>());
    }

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi().AddNamespace(KubernetesNamespace);

    /// <summary>Stores the ingress an earlier apply of deployment generation 1 created.</summary>
    private static V1Ingress SeedOwnedIngress(FakeKubernetesApi api) => api.Seed(
        new V1Ingress
        {
            Metadata = new V1ObjectMeta
            {
                Name = "web-api-ing",
                NamespaceProperty = KubernetesNamespace,
                Labels = new Dictionary<string, string>(
                    new WorkloadIdentityLabels(
                        TenantId,
                        ResourceGroupId,
                        IsolationScopeId,
                        RuntimeCellId,
                        TargetId,
                        "WebService",
                        ResourceId,
                        DeploymentId).ToDictionary()),
                Annotations = new Dictionary<string, string> { ["vpole.cloud/deployment-generation"] = "1" },
            },
        });

    private static Task<ResolveRuntimeRegistryAccessOutcome> UnexpectedRegistryAccess(
        string tenantId,
        CancellationToken cancellationToken = default) => throw new XunitException(
        "An image without a pull secret must not request registry credentials.");

    private static Task<ResolveRuntimeRegistryAccessOutcome> UnavailableRegistryAccess(
        string tenantId,
        CancellationToken cancellationToken = default) => Task.FromResult<ResolveRuntimeRegistryAccessOutcome>(
        new ResolveRuntimeRegistryAccessError(new TenantContainerRegistryNotReady(tenantId)));

    private static Task<ReconcileResourceIngressPolicyOutcome> SuccessfulPolicy(
        ResourceIngressPolicyRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied());

    private sealed class RecordingReader(
        WebService webService
    )
    {
        public bool MissingLogicalResource { get; init; }
        public long CurrentGeneration { get; set; } = 1;

        public List<(string TenantId, string ResourceId, string DeploymentId, long ResourceRevision, long Generation)>
            ApplyRequests { get; } = [];

        public List<(string TenantId, string ResourceId)> DeleteRequests { get; } = [];

        public Task<WebServiceDeploymentPersistenceSnapshot?> LoadSnapshot(
            string tenantId,
            string webServiceId,
            string resourceDeploymentId,
            long resourceRevision,
            long deploymentGeneration,
            CancellationToken cancellationToken = default)
        {
            ApplyRequests.Add((tenantId, webServiceId, resourceDeploymentId, resourceRevision, deploymentGeneration));
            return Task.FromResult<WebServiceDeploymentPersistenceSnapshot?>(
                new WebServiceDeploymentPersistenceSnapshot(
                    webService,
                    ReleaseId,
                    webService.ActiveRevision,
                    resourceDeploymentId,
                    deploymentGeneration,
                    NowUtc));
        }

        public Task<WebService?> LoadById(
            string tenantId,
            string webServiceId,
            CancellationToken cancellationToken = default)
        {
            DeleteRequests.Add((tenantId, webServiceId));
            return Task.FromResult<WebService?>(MissingLogicalResource ? null : webService);
        }

        public Task<PlacementSummaryDto?>
            LoadExactDeployment(
                LoadExactResourceDeploymentRequest request,
                CancellationToken cancellationToken = default) => Task.FromResult<PlacementSummaryDto?>(
            new PlacementSummaryDto(
                DeploymentId,
                IsolationScopeId,
                RuntimeCellId,
                TargetId,
                DesiredGeneration: CurrentGeneration,
                ObservedGeneration: 0,
                Status: ResourceDeploymentStatus.Pending,
                FailureCode: null,
                Compute: new ComputeConfigurationSummaryDto(
                    new ComputeProfileReference("profile-1"),
                    "test",
                    new ComputeResourceValuesDto(100, 128),
                    new ComputeResourceValuesDto(100, 128),
                    []),
                Endpoints: [],
                ResourceRevision: 1,
                FixedReplicas: 1,
                Ingress: null,
                DeploymentRevision: 1,
                DesiredOperation: ResourceDeploymentDesiredOperation.Apply,
                Isolation: new ResourceDeploymentIsolationDto(
                    "Unknown",
                    "EnforcementRequired",
                    "EnforcementNotEstablished",
                    null),
                FailedAttempts: 0,
                Retryable: false,
                RetryNotBeforeUtc: null));
    }
}
