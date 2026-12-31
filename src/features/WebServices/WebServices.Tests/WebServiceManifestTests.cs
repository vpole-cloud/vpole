// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.WebServices.Tests;

[Trait("Layer", "Manifest")]
[Trait("Concern", "Rendering")]
[Trait("Scope", "ManifestOnly")]
[Trait("Feature", "WebServices")]
public sealed class WebServiceManifestTests
{
    private const string WebServiceId = "507f1f77bcf86cd799439031";
    private const string ResourceGroupId = "507f1f77bcf86cd799439032";
    private const string IsolationScopeId = "507f1f77bcf86cd799439033";

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    [Fact]
    public void Awaiting_artifact_cannot_render_workload_or_routes_and_promotion_uses_digest()
    {
        var subject = CreateSubject();
        const string configurationId = "6b800088b213917a38c38011";
        const string jobId = "6b800088b213917a38c38012";
        var awaiting = subject.WebService with
        {
            Spec = subject.WebService.Spec with { Image = WebServiceImageFactory.Pending(configurationId) },
            Lifecycle = new AwaitingFirstArtifactWebServiceLifecycle(),
        };
        var inert = subject with { WebService = awaiting };
        Assert.Throws<InvalidOperationException>(() => inert.ToDeployment());
        Assert.Null(inert.ToIngress());
        Assert.Null(inert.ToImagePullSecret());

        var digest = "sha256:" + new string('b', 64);
        var image = Assert.IsType<ImageInfo>(subject.WebService.Spec.Image);
        var promoted = awaiting.PromoteArtifact(
            DeliveredSourceBuildImage.Create(configurationId, image, digest, jobId, 1));
        var active = subject with { WebService = promoted };
        Assert.Equal(
            $"{image.Server}/{image.Name}@{digest}",
            Assert.Single(active.ToDeployment().Spec.Template.Spec.Containers).Image);
    }

    [Fact]
    public void Dependency_environment_uses_target_values_and_native_key_references_without_plaintext_in_ConfigMap()
    {
        var subject = CreateSubject();
        var config = subject.WebService.Spec.Config with
        {
            ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty.Add(
                "PGHOST",
                new ConnectionEnvironmentReference("connection", "Host", ConfigurationKey: null)),
            SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                "PGPASSWORD",
                new SecretEnvironmentReference("logical-secret", "password")),
        };
        subject = subject with
        {
            WebService = subject.WebService with { Spec = subject.WebService.Spec with { Config = config } },
        };
        Assert.Throws<InvalidOperationException>(() => subject.ToDeployment());
        subject = subject with
        {
            ResolvedEnvironment =
            [
                new V1EnvVar { Name = "PGHOST", Value = "database.first.svc.cluster.local" },
                new V1EnvVar
                {
                    Name = "PGPASSWORD",
                    ValueFrom = new V1EnvVarSource
                    {
                        SecretKeyRef = new V1SecretKeySelector
                            { Name = "projection", Key = "MAPPED_PASSWORD", Optional = false },
                    },
                },
            ],
        };
        var env = Assert.Single(subject.ToDeployment().Spec.Template.Spec.Containers).Env;
        Assert.Equal("database.first.svc.cluster.local", env.Single(item => item.Name == "PGHOST").Value);
        var password = env.Single(item => item.Name == "PGPASSWORD");
        Assert.Null(password.Value);
        Assert.Equal("MAPPED_PASSWORD", password.ValueFrom.SecretKeyRef.Key);
        Assert.False(password.ValueFrom.SecretKeyRef.Optional);
        Assert.DoesNotContain("PGPASSWORD", subject.ToConfigMap().Data.Keys);
        var other = subject with
        {
            ResolvedEnvironment = subject.ResolvedEnvironment.SetItem(
                0,
                new V1EnvVar { Name = "PGHOST", Value = "database.second.svc.cluster.local" }),
        };
        Assert.NotEqual(env[0].Value, Assert.Single(other.ToDeployment().Spec.Template.Spec.Containers).Env[0].Value);
    }

    [Fact]
    public void PlacementIdentity_IsStableAcrossRevisions_AndSeparatesRecreatedResources()
    {
        var subject = CreateSubject();
        var identity = new WorkloadIdentityLabels(
            subject.WebService.TenantId,
            subject.WebService.ResourceGroupId,
            "scope-44",
            "cell-44",
            "target-44",
            "WebService",
            subject.WebService.Id,
            "deployment-44");
        subject = subject with { PlacementIdentity = identity };
        var workload = subject.ToDeployment();
        var service = subject.ToService()!;
        Assert.Equal(identity.ToDictionary(), workload.Spec.Template.Metadata.Labels);
        Assert.Equal(identity.ToDictionary(), service.Metadata.Labels);
        Assert.All(
            service.Spec.Selector,
            pair => Assert.Equal(pair.Value, workload.Spec.Template.Metadata.Labels[pair.Key]));
        var revised = subject with
        {
            WebService = subject.WebService with { Revision = subject.WebService.Revision + 1 },
        };
        Assert.Equal(workload.Spec.Selector.MatchLabels, revised.ToDeployment().Spec.Selector.MatchLabels);
        Assert.Equal(service.Spec.Selector, revised.ToService()!.Spec.Selector);
        const string replacementId = "700000000000000000000044";
        var replacement = subject with
        {
            WebService = subject.WebService with { Id = replacementId },
            PlacementIdentity = identity with
            {
                ResourceId = replacementId,
                ResourceDeploymentId = "replacement-deployment-44",
            },
        };
        Assert.Equal(subject.WebService.Name, replacement.WebService.Name);
        Assert.Equal(replacementId, replacement.ToService()!.Spec.Selector["vpole.cloud/resource-id"]);
        Assert.NotEqual(
            service.Spec.Selector["vpole.cloud/resource-id"],
            replacement.ToDeployment().Spec.Template.Metadata.Labels["vpole.cloud/resource-id"]);
        Assert.DoesNotContain("app", service.Spec.Selector.Keys);
    }

    [Fact]
    public void ToConfigMap_UsesEnvironmentVariables_AndManagedMetadata()
    {
        var manifest = CreateSubject();

        var configMap = manifest.ToConfigMap();

        Assert.Equal("web-api-gateway-config", configMap.Metadata.Name);
        Assert.Equal("pole-apps", configMap.Metadata.NamespaceProperty);
        Assert.Equal("Development", configMap.Data["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("pole-server", configMap.Metadata.Annotations["app.kubernetes.io/managed-by"]);
        Assert.Equal(WebServiceId, configMap.Metadata.Labels["vpole.cloud/resource-id"]);
    }

    [Fact]
    public void ToDeployment_UsesImagePortsProbesAndResolvedCompute()
    {
        var manifest = CreateSubject();

        var deployment = manifest.ToDeployment();
        var container = Assert.Single(deployment.Spec.Template.Spec.Containers);

        Assert.Equal("web-api-gateway", deployment.Metadata.Name);
        Assert.Equal("pole-apps", deployment.Metadata.NamespaceProperty);
        Assert.Equal(2, deployment.Spec.Replicas);
        Assert.Equal("registry.example.com/platform/api-gateway:2026.04.1", container.Image);
        Assert.Equal("regcred", Assert.Single(deployment.Spec.Template.Spec.ImagePullSecrets).Name);
        var port = Assert.Single(container.Ports);
        Assert.Equal(8080, port.ContainerPort);
        Assert.Equal("TCP", port.Protocol);
        Assert.Equal("p0-80", port.Name);
        Assert.Equal("web-api-gateway-config", Assert.Single(container.EnvFrom).ConfigMapRef.Name);
        Assert.Equal("/health/startup", container.StartupProbe.HttpGet.Path);
        Assert.Equal("/health/live", container.LivenessProbe.HttpGet.Path);
        Assert.Equal("/health/ready", container.ReadinessProbe.HttpGet.Path);
        Assert.Equal("1", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", container.Resources.Requests["memory"].ToString());
        Assert.Equal("2", container.Resources.Limits["cpu"].ToString());
        Assert.Equal("512Mi", container.Resources.Limits["memory"].ToString());
        Assert.Equal("1", container.Resources.Requests["nvidia.com/gpu"].ToString());
        Assert.Equal("linux", deployment.Spec.Template.Spec.NodeSelector["kubernetes.io/os"]);
        Assert.Equal("workload-runtime", deployment.Spec.Template.Spec.RuntimeClassName);
    }

    [Fact]
    public void ToDeployment_MeetsRestrictedPodSecurity_AndKeepsLowPortsAvailableToNonRootImages()
    {
        var pod = CreateSubject().ToDeployment().Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.False(pod.AutomountServiceAccountToken);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Null(pod.SecurityContext.RunAsUser);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);
        var sysctl = Assert.Single(pod.SecurityContext.Sysctls);
        Assert.Equal(("net.ipv4.ip_unprivileged_port_start", "0"), (sysctl.Name, sysctl.Value));
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
        Assert.Null(container.SecurityContext.Capabilities.Add);
        // Ordinary images write to their own filesystem; the restricted standard does not forbid it.
        Assert.Null(container.SecurityContext.ReadOnlyRootFilesystem);
    }

    [Fact]
    public void Wait_for_the_network_policy_comes_before_the_service_and_gets_nothing_of_it()
    {
        var subject = CreateSubject();
        var pod = (subject with { NetworkPolicyWaitImage = NetworkPolicyWait.DefaultImage }).ToDeployment()
            .Spec.Template.Spec;

        var wait = Assert.Single(pod.InitContainers);
        Assert.Equal(NetworkPolicyWait.DefaultImage, wait.Image);
        // The container of a service has its name, and two containers of a pod cannot share one.
        Assert.True(wait.Name.Length > WebServiceName.MaximumLength, wait.Name);
        Assert.Null(wait.RestartPolicy);
        Assert.Null(wait.Env);
        Assert.Null(wait.EnvFrom);
        Assert.Null(wait.VolumeMounts);
        // The image names no user, and the pod refuses root.
        Assert.True(wait.SecurityContext.RunAsUser > 0);
        Assert.True(wait.SecurityContext.RunAsNonRoot);
        Assert.True(wait.SecurityContext.ReadOnlyRootFilesystem);
        Assert.False(wait.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal(["ALL"], wait.SecurityContext.Capabilities.Drop);
        Assert.Equal(
            ("10m", "16Mi", "64Mi"),
            (wait.Resources.Requests["cpu"].ToString(), wait.Resources.Requests["memory"].ToString(),
                wait.Resources.Limits["memory"].ToString()));

        Assert.Null(subject.ToDeployment().Spec.Template.Spec.InitContainers);
    }

    [Fact]
    public void Pod_gets_no_variables_of_other_Services() =>
        Assert.False(CreateSubject().ToDeployment().Spec.Template.Spec.EnableServiceLinks);

    [Fact]
    public void ToDeployment_DeclaresEachTargetPortAndProtocolOnce()
    {
        var manifest = CreateSubject(
            portMappings:
            [
                new PortMapping(80, "8080", "TCP", "http"),
                new PortMapping(81, "8080", "TCP", "alias"),
                new PortMapping(53, "8080", "UDP", "dns"),
                new PortMapping(9090, "9090", "TCP", "metrics"),
            ]);

        var ports = Assert.Single(manifest.ToDeployment().Spec.Template.Spec.Containers).Ports;

        Assert.Equal(
            [("p0-80", 8080, "TCP"), ("p2-53", 8080, "UDP"), ("p3-9090", 9090, "TCP")],
            ports.Select(port => (port.Name, port.ContainerPort, port.Protocol)));
    }

    [Fact]
    public void Metrics_setting_names_a_container_port_and_its_path_stands_on_the_Service()
    {
        var without = CreateSubject();
        var with = WithMetrics(without, 9464);

        Assert.DoesNotContain(Ports(without), port => port.Name == WebServiceInKubernetes.MetricsPortName);
        var metrics = Assert.Single(Ports(with), port => port.Name == WebServiceInKubernetes.MetricsPortName);
        Assert.Equal((9464, "TCP"), (metrics.ContainerPort, metrics.Protocol));
        Assert.Equal(Ports(without).Count + 1, Ports(with).Count);
        Assert.False(without.ToService()!.Metadata.Annotations.ContainsKey(PoleMetadataKeys.MetricsPath));
        Assert.Equal(
            WebServiceMetrics.DefaultPath,
            with.ToService()!.Metadata.Annotations[PoleMetadataKeys.MetricsPath]);
        Assert.DoesNotContain(
            PoleMetadataKeys.MetricsPath,
            with.ToDeployment().Spec.Template.Metadata.Annotations?.Keys ?? []);
        Assert.Equal(Json(without.ToService()!.Spec), Json(with.ToService()!.Spec));
        Assert.Equal(Json(without.ToIngress()), Json(with.ToIngress()));
    }

    [Fact]
    public void Metrics_port_that_is_also_mapped_is_declared_once_under_its_own_name()
    {
        var without = CreateSubject();
        var mapped = Ports(without)[0];

        var with = WithMetrics(without, mapped.ContainerPort);

        var port = Assert.Single(
            Ports(with),
            port => port.ContainerPort == mapped.ContainerPort && port.Protocol == "TCP");
        Assert.Equal(WebServiceInKubernetes.MetricsPortName, port.Name);
        Assert.Equal(Ports(without).Count, Ports(with).Count);
        Assert.Equal(Json(without.ToService()!.Spec), Json(with.ToService()!.Spec));
    }

    [Fact]
    public void Service_without_port_mappings_has_only_the_metrics_port_and_no_connection_endpoint()
    {
        var worker = WithMetrics(WithoutPorts(), 9464);

        var port = Assert.Single(worker.ToService()!.Spec.Ports);
        Assert.Equal(
            (WebServiceInKubernetes.MetricsPortName, 9464, "9464", "TCP"),
            (port.Name, port.Port, port.TargetPort.Value, port.Protocol));
        Assert.Empty(WebServiceConnectionEndpointCatalog.FromConfig(worker.WebService.Spec.Config, "worker"));
    }

    [Fact]
    public void Service_without_port_mappings_and_metrics_has_no_Service() => Assert.Null(WithoutPorts().ToService());

    [Fact]
    public void Probe_uses_the_chosen_kind_and_keeps_its_times()
    {
        var pod = Pod(
            new ProbeSpec(
                new ProbeConfig(new TcpProbe("1883"), 1, 2, 3, 4, 1),
                new ProbeConfig(new CommandProbe(new ProcessArguments(["/bin/check", "--live"])), 5, 6, 7, 8, 1),
                Readiness: null));

        Assert.Equal("1883", pod.StartupProbe.TcpSocket.Port.Value);
        Assert.Equal((null, null), (pod.StartupProbe.HttpGet, pod.StartupProbe.Exec));
        Assert.Equal(
            (1, 2, 3, 4, 1),
            (pod.StartupProbe.InitialDelaySeconds, pod.StartupProbe.PeriodSeconds, pod.StartupProbe.TimeoutSeconds,
                pod.StartupProbe.FailureThreshold, pod.StartupProbe.SuccessThreshold));
        Assert.Equal(["/bin/check", "--live"], pod.LivenessProbe.Exec.Command);
        Assert.Equal((null, null), (pod.LivenessProbe.HttpGet, pod.LivenessProbe.TcpSocket));
        Assert.Null(pod.ReadinessProbe);
    }

    [Fact]
    public void Command_arguments_and_user_replace_those_of_the_image()
    {
        var subject = WithProcess(["node"], ["worker.js", ""], 1000) with
        {
            NetworkPolicyWaitImage = NetworkPolicyWait.DefaultImage,
        };
        var pod = subject.ToDeployment().Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.Equal(["node"], container.Command);
        Assert.Equal(["worker.js", ""], container.Args);
        Assert.Equal((true, 1000L), (pod.SecurityContext.RunAsNonRoot, pod.SecurityContext.RunAsUser));
        // Without a group setting, the image decides about the group.
        Assert.Null(pod.SecurityContext.RunAsGroup);
        Assert.Null(container.SecurityContext.RunAsUser);
        // The pod waits with an image of vPole, which keeps its own user.
        Assert.Equal(10001, Assert.Single(pod.InitContainers).SecurityContext.RunAsUser);
    }

    [Fact]
    public void Service_without_command_arguments_and_user_keeps_those_of_the_image()
    {
        var pod = CreateSubject().ToDeployment().Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.Null(container.Command);
        Assert.Null(container.Args);
        Assert.Null(pod.SecurityContext.RunAsUser);
    }

    /// <summary>
    ///     Kubernetes turns <c>$$</c> into <c>$</c> and replaces <c>$(NAME)</c>, so the text needs an escape to arrive as it
    ///     was written. A probe has the same rule, but knows fewer variables.
    /// </summary>
    [Theory]
    [InlineData("echo $$", "echo $$$$")]
    [InlineData("--db=$(DB_HOST)", "--db=$$(DB_HOST)")]
    [InlineData("touch /tmp/$(date +%s)", "touch /tmp/$$(date +%s)")]
    [InlineData("$$(DB_HOST)", "$$$$(DB_HOST)")]
    [InlineData("costs 5$", "costs 5$$")]
    [InlineData("no dollar", "no dollar")]
    public void Command_reaches_the_process_as_it_was_written(string written, string rendered)
    {
        var container = Assert.Single(
            WithProcess(["sh", "-c", written], [written], null).ToDeployment().Spec.Template.Spec.Containers);
        var probe = new ProbeConfig(new CommandProbe(new ProcessArguments(["sh", "-c", written])), 5, 6, 7, 8, 1);

        Assert.Equal(["sh", "-c", rendered], container.Command);
        Assert.Equal([rendered], container.Args);
        Assert.Equal(["sh", "-c", rendered], Pod(new ProbeSpec(null, null, probe)).ReadinessProbe.Exec.Command);
    }

    private static WebServiceInKubernetes WithProcess(
        ImmutableList<string> command,
        ImmutableList<string> args,
        int? userId)
    {
        var subject = CreateSubject();
        return subject with
        {
            WebService = subject.WebService with
            {
                Spec = subject.WebService.Spec with
                {
                    Command = new ProcessArguments(command),
                    Args = new ProcessArguments(args),
                    UserId = userId,
                },
            },
        };
    }

    /// <summary>Without the wait, a version that ends right after its start would replace the running one.</summary>
    [Fact]
    public void Deployment_waits_before_an_instance_counts_as_available_only_without_a_readiness_probe()
    {
        var subject = CreateSubject();
        var probes = subject.WebService.Spec.Probes;

        Assert.Null(subject.ToDeployment().Spec.MinReadySeconds);
        Assert.Equal(10, WithProbes(probes with { Readiness = null }).ToDeployment().Spec.MinReadySeconds);
        Assert.Null(WithProbes(new ProbeSpec(null, null, probes.Readiness)).ToDeployment().Spec.MinReadySeconds);
    }

    private static V1Container Pod(ProbeSpec probes) =>
        Assert.Single(WithProbes(probes).ToDeployment().Spec.Template.Spec.Containers);

    private static WebServiceInKubernetes WithProbes(ProbeSpec probes)
    {
        var subject = CreateSubject();
        return subject with
        {
            WebService = subject.WebService with { Spec = subject.WebService.Spec with { Probes = probes } },
        };
    }

    private static WebServiceInKubernetes WithoutPorts()
    {
        var subject = CreateSubject();
        return WithConfig(subject, subject.WebService.Spec.Config with { PortMappings = [] });
    }

    [Fact]
    public void Metrics_path_alone_does_not_restart_the_pods()
    {
        var subject = WithMetrics(CreateSubject(), 9464);
        var spec = subject.WebService.Spec;
        var moved = subject with
        {
            WebService = subject.WebService with
            {
                Spec = spec with { Metrics = spec.Metrics! with { Path = "/other" } },
            },
        };

        Assert.Equal(Json(subject.ToDeployment().Spec.Template), Json(moved.ToDeployment().Spec.Template));
    }

    [Fact]
    public void ToDeployment_NamesTheServiceAndItsIdsForOpenTelemetry()
    {
        var subject = CreateSubject();
        var identity = subject.PlacementIdentity;

        var environment = TelemetryEnvironment(subject);

        Assert.Equal(subject.WebService.Name, environment["OTEL_SERVICE_NAME"]);
        Assert.Equal(
            $"vpole.tenant.id={identity.TenantId},vpole.resource_group.id={identity.ResourceGroupId}," +
            $"vpole.resource.id={identity.ResourceId},vpole.resource_deployment.id={identity.ResourceDeploymentId}",
            environment["OTEL_RESOURCE_ATTRIBUTES"]);
    }

    [Theory]
    [InlineData("OTEL_SERVICE_NAME", "mine", "OTEL_RESOURCE_ATTRIBUTES")]
    [InlineData("OTEL_RESOURCE_ATTRIBUTES", "team=shop", "OTEL_SERVICE_NAME")]
    [InlineData("OTEL_RESOURCE_ATTRIBUTES", "team=shop, service.name=mine", "")]
    public void OpenTelemetry_variables_of_the_user_win(
        string name,
        string value,
        string remaining)
    {
        var subject = CreateSubject();
        var config = subject.WebService.Spec.Config;
        subject = WithConfig(
            subject,
            config with { EnvironmentVariables = config.EnvironmentVariables.SetItem(name, value) });

        // The container's own list would override the ConfigMap, so the user's name must not be in it.
        Assert.Equal(value, subject.ToConfigMap().Data[name]);
        Assert.Equal(remaining, string.Join(',', TelemetryEnvironment(subject).Keys));
    }

    [Fact]
    public void OpenTelemetry_variable_from_a_Secret_is_declared_once()
    {
        const string name = WorkloadTelemetryIdentity.ServiceNameVariable;
        var subject = CreateSubject();
        subject = WithConfig(
                subject,
                subject.WebService.Spec.Config with
                {
                    SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                        name,
                        new SecretEnvironmentReference("logical-secret", "name")),
                }) with
            {
                ResolvedEnvironment = [new V1EnvVar { Name = name, Value = "resolved" }],
            };

        Assert.Equal("resolved", TelemetryEnvironment(subject)[name]);
    }

    private static WebServiceInKubernetes WithConfig(WebServiceInKubernetes subject, WebServiceConfig config) => subject
        with
        {
            WebService = subject.WebService with { Spec = subject.WebService.Spec with { Config = config } },
        };

    private static WebServiceInKubernetes WithMetrics(WebServiceInKubernetes subject, int port) => subject with
    {
        WebService = subject.WebService with
        {
            Spec = subject.WebService.Spec with
            {
                Metrics = new WebServiceMetrics(port, WebServiceMetrics.DefaultPath),
            },
        },
    };

    private static IList<V1ContainerPort> Ports(WebServiceInKubernetes subject) =>
        Assert.Single(subject.ToDeployment().Spec.Template.Spec.Containers).Ports;

    private static Dictionary<string, string> TelemetryEnvironment(WebServiceInKubernetes subject) => Assert
        .Single(subject.ToDeployment().Spec.Template.Spec.Containers)
        .Env
        .Where(item => item.Name.StartsWith("OTEL_", StringComparison.Ordinal))
        .ToDictionary(item => item.Name, item => item.Value);

    private static string Json(object? manifest) => JsonSerializer.Serialize(manifest);

    [Fact]
    public void ToDeployment_WithDeploymentMetadata_AddsReleaseAnnotationsToTheDeployment()
    {
        var manifest = CreateSubject();
        var requestedAt = new DateTime(2026, 7, 7, 12, 30, 0, DateTimeKind.Utc);

        var deployment = manifest.ToDeployment(WebServiceReleaseDeploymentMetadata.Create("release-7", 7, requestedAt));

        var annotations = deployment.Metadata.Annotations;
        Assert.Equal(WebServiceId, deployment.Metadata.Labels["vpole.cloud/resource-id"]);
        Assert.Equal("release-7", annotations["vpole.cloud/release-id"]);
        Assert.Equal("7", annotations["vpole.cloud/revision"]);
        Assert.Equal("2026-07-07T12:30:00.0000000Z", annotations["vpole.cloud/deployment-requested-at"]);
    }

    [Fact]
    public void ToDeployment_WithResourceDeploymentMetadata_AddsPlacementAnnotations()
    {
        var manifest = CreateSubject();
        var requestedAt = new DateTime(2026, 7, 7, 12, 30, 0, DateTimeKind.Utc);
        var metadata = WebServiceResourceDeploymentMetadata.Create(
            "release-4",
            desiredGeneration: 9,
            logicalRevision: 4,
            requestedAt);

        var deployment = manifest.ToDeployment(metadata);

        var annotations = deployment.Metadata.Annotations;
        Assert.Equal("release-4", annotations["vpole.cloud/release-id"]);
        Assert.Equal("9", annotations["vpole.cloud/deployment-generation"]);
        Assert.Equal("4", annotations["vpole.cloud/revision"]);
        // The labels already carry the identity of the placement.
        Assert.Empty(annotations.Keys.Intersect(deployment.Metadata.Labels.Keys));
    }

    [Fact]
    public void Pod_template_carries_only_what_must_restart_the_pods()
    {
        var manifest = CreateSubject();
        var metadata = WebServiceReleaseDeploymentMetadata.Create("release-7", 7, DateTime.UnixEpoch);

        var plain = manifest.ToDeployment(metadata).Spec.Template.Metadata.Annotations;
        var full = (manifest with
            {
                ConfigurationHash = "hash",
                WebService = manifest.WebService.Redeploy(),
            }).ToDeployment(metadata)
            .Spec.Template.Metadata.Annotations;

        Assert.Equal(["app.kubernetes.io/managed-by"], plain.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            [
                "app.kubernetes.io/managed-by", "vpole.cloud/configuration-hash", "vpole.cloud/restart-revision",
            ],
            full.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("hash", full["vpole.cloud/configuration-hash"]);
    }

    /// <summary>
    ///     Any difference here restarts the pods of every service like this one. Change the text only when that is intended.
    /// </summary>
    [Fact]
    public void Pod_of_a_service_with_HTTP_probes_is_unchanged() => Assert.Equal(
        """
        {
          "metadata": {
            "annotations": {
              "app.kubernetes.io/managed-by": "pole-server"
            },
            "labels": {
              "vpole.cloud/tenant-id": "507f1f77bcf86cd799439011",
              "vpole.cloud/resource-group-id": "507f1f77bcf86cd799439032",
              "vpole.cloud/isolation-scope-id": "scope-44",
              "vpole.cloud/runtime-cell-id": "cell-44",
              "vpole.cloud/deployment-target-id": "target-44",
              "vpole.cloud/resource-type": "WebService",
              "vpole.cloud/resource-id": "507f1f77bcf86cd799439031",
              "vpole.cloud/resource-deployment-id": "deployment-44"
            }
          },
          "spec": {
            "automountServiceAccountToken": false,
            "containers": [
              {
                "env": [
                  {
                    "name": "OTEL_SERVICE_NAME",
                    "value": "api-gateway"
                  },
                  {
                    "name": "OTEL_RESOURCE_ATTRIBUTES",
                    "value": "vpole.tenant.id=507f1f77bcf86cd799439011,vpole.resource_group.id=507f1f77bcf86cd799439032,vpole.resource.id=507f1f77bcf86cd799439031,vpole.resource_deployment.id=deployment-44"
                  }
                ],
                "envFrom": [
                  {
                    "configMapRef": {
                      "name": "web-api-gateway-config"
                    }
                  }
                ],
                "image": "registry.example.com/platform/api-gateway:2026.04.1",
                "livenessProbe": {
                  "failureThreshold": 3,
                  "httpGet": {
                    "path": "/health/live",
                    "port": 8080
                  },
                  "initialDelaySeconds": 10,
                  "periodSeconds": 10,
                  "successThreshold": 1,
                  "timeoutSeconds": 5
                },
                "name": "api-gateway",
                "ports": [
                  {
                    "containerPort": 8080,
                    "name": "p0-80",
                    "protocol": "TCP"
                  }
                ],
                "readinessProbe": {
                  "failureThreshold": 3,
                  "httpGet": {
                    "path": "/health/ready",
                    "port": 8080
                  },
                  "initialDelaySeconds": 10,
                  "periodSeconds": 10,
                  "successThreshold": 1,
                  "timeoutSeconds": 5
                },
                "resources": {
                  "limits": {
                    "cpu": "2",
                    "memory": "512Mi",
                    "nvidia.com/gpu": "1"
                  },
                  "requests": {
                    "cpu": "1",
                    "memory": "256Mi",
                    "nvidia.com/gpu": "1"
                  }
                },
                "securityContext": {
                  "allowPrivilegeEscalation": false,
                  "capabilities": {
                    "drop": [
                      "ALL"
                    ]
                  },
                  "runAsNonRoot": true
                },
                "startupProbe": {
                  "failureThreshold": 3,
                  "httpGet": {
                    "path": "/health/startup",
                    "port": 8080
                  },
                  "initialDelaySeconds": 10,
                  "periodSeconds": 10,
                  "successThreshold": 1,
                  "timeoutSeconds": 5
                }
              }
            ],
            "enableServiceLinks": false,
            "imagePullSecrets": [
              {
                "name": "regcred"
              }
            ],
            "nodeSelector": {
              "kubernetes.io/os": "linux"
            },
            "runtimeClassName": "workload-runtime",
            "securityContext": {
              "runAsNonRoot": true,
              "seccompProfile": {
                "type": "RuntimeDefault"
              },
              "sysctls": [
                {
                  "name": "net.ipv4.ip_unprivileged_port_start",
                  "value": "0"
                }
              ]
            }
          }
        }
        """,
        JsonSerializer.Serialize(
            JsonElement.Parse(KubernetesJson.Serialize(CreateSubject().ToDeployment().Spec.Template)),
            IndentedJson),
        ignoreLineEndingDifferences: true);

    [Fact]
    public void ToService_UsesConfiguredPorts_AndLabels()
    {
        var manifest = CreateSubject();

        var service = manifest.ToService()!;

        Assert.Equal("web-api-gateway-svc", service.Metadata.Name);
        Assert.Equal("pole-apps", service.Metadata.NamespaceProperty);
        Assert.Equal("ClusterIP", service.Spec.Type);

        var ports = service.Spec.Ports;
        Assert.Equal(2, ports.Count);
        Assert.Equal("p0-80", ports[0].Name);
        Assert.Equal(80, ports[0].Port);
        Assert.Equal("8080", ports[0].TargetPort.Value);
        Assert.Equal("TCP", ports[0].Protocol);
        Assert.Equal("p1-9090", ports[1].Name);
        Assert.Equal(9090, ports[1].Port);
        Assert.Equal("metrics", ports[1].TargetPort.Value);
        Assert.Equal("TCP", ports[1].Protocol);
        Assert.Equal(WebServiceId, service.Spec.Selector["vpole.cloud/resource-id"]);
    }

    [Fact]
    public void ToIngress_UsesAllResolvedHostnamesAndFirstServicePort()
    {
        var manifest = CreateSubject();

        var ingress = manifest.ToIngress();
        Assert.NotNull(ingress);
        Assert.Equal(["api.example.com", "api.example.net"], ingress.Spec.Rules.Select(rule => rule.Host));
        var path = Assert.Single(ingress.Spec.Rules[0].Http.Paths);
        var tls = Assert.Single(ingress.Spec.Tls);

        Assert.Equal("web-api-gateway-ing", ingress.Metadata.Name);
        Assert.Equal("pole-apps", ingress.Metadata.NamespaceProperty);
        Assert.Equal("nginx-private", ingress.Spec.IngressClassName);
        Assert.Equal("web-api-gateway-svc", path.Backend.Service.Name);
        Assert.Equal(80, path.Backend.Service.Port.Number);
        Assert.Equal("pole-private-issuer", ingress.Metadata.Annotations["cert-manager.io/cluster-issuer"]);
        Assert.Equal(["api.example.com", "api.example.net"], tls.Hosts);
        Assert.Equal("web-api-gateway-tls", tls.SecretName);
    }

    [Fact]
    public void ToImagePullSecret_ReturnsDockerConfigJson_WhenSecretIsConfigured()
    {
        var manifest = CreateSubject();

        var secret = manifest.ToImagePullSecret("pole-user", "pole-pass");

        Assert.NotNull(secret);
        Assert.Equal("regcred", secret.Metadata.Name);
        Assert.Equal("pole-apps", secret.Metadata.NamespaceProperty);
        Assert.Equal("kubernetes.io/dockerconfigjson", secret.Type);
        Assert.All(
            manifest.PlacementIdentity.ToDictionary(),
            pair => Assert.Equal(pair.Value, secret.Metadata.Labels[pair.Key]));

        var dockerConfig
            = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(secret.Data[".dockerconfigjson"]));
        var auths = dockerConfig.GetProperty("auths");
        var registry = auths.GetProperty("registry.example.com");

        Assert.Equal("pole-user", registry.GetProperty("username").GetString());
        Assert.Equal("pole-pass", registry.GetProperty("password").GetString());
    }

    [Fact]
    public void ToImagePullSecret_ReturnsNull_WhenSecretIsNotConfigured()
    {
        var manifest = CreateSubject(imageSecretName: null);

        Assert.Null(manifest.ToImagePullSecret());
    }

    [Fact]
    public void ToHorizontalPodAutoscaler_ReturnsNull_WhenAutoscalingIsDisabled()
    {
        var manifest = CreateSubject();

        Assert.Null(manifest.ToHorizontalPodAutoscaler());
    }

    [Fact]
    public void ToHorizontalPodAutoscaler_UsesAutoscalingValues_WhenConfigured()
    {
        var manifest = CreateSubject(
            autoscaling: new AutoscalingSpec(MinReplicas: 2, MaxReplicas: 5, Metric: new AutoscalingMetric("cpu", 80)));

        var hpa = manifest.ToHorizontalPodAutoscaler();

        Assert.NotNull(hpa);
        Assert.Equal("web-api-gateway-hpa", hpa.Metadata.Name);
        Assert.Equal("pole-apps", hpa.Metadata.NamespaceProperty);
        Assert.Equal("web-api-gateway", hpa.Spec.ScaleTargetRef.Name);
        Assert.Equal(2, hpa.Spec.MinReplicas);
        Assert.Equal(5, hpa.Spec.MaxReplicas);
    }

    [Fact]
    public void Longest_name_stays_within_the_limit_of_a_Service_name()
    {
        var name = new string('a', WebServiceName.MaximumLength);

        Assert.All(
            [
                WebServiceInKubernetes.BuildDeploymentName(name),
                WebServiceInKubernetes.BuildConfigMapName(name),
                WebServiceInKubernetes.BuildServiceName(name),
                WebServiceInKubernetes.BuildIngressName(name),
                WebServiceInKubernetes.BuildTlsSecretName(name),
                WebServiceInKubernetes.BuildAutoscalerName(name),
            ],
            item => Assert.InRange(item.Length, 1, 63));
    }

    private static WebServiceInKubernetes CreateSubject(
        string? imageSecretName = "regcred",
        AutoscalingSpec? autoscaling = null,
        ImmutableList<PortMapping>? portMappings = null)
    {
        var spec = WebServiceTestData.CreateSpec() with
        {
            Image = new ImageInfo("registry.example.com", "platform/api-gateway", "2026.04.1", imageSecretName),
            Config = new WebServiceConfig
            {
                EnvironmentVariables = new Dictionary<string, string>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development",
                    ["LOG_LEVEL"] = "Debug",
                }.ToImmutableDictionary(),
                PortMappings = portMappings ??
                [
                    new PortMapping(80, "8080", "TCP", "http"), new PortMapping(9090, "metrics", "TCP", "metrics")
                ],
                ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
                SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
            },
            Probes = new ProbeSpec(
                Startup: WebServiceTestData.HttpCheck("/health/startup", "8080"),
                Liveness: WebServiceTestData.HttpCheck("/health/live", "8080"),
                Readiness: WebServiceTestData.HttpCheck("/health/ready", "8080")),
            Autoscaling = autoscaling,
        };

        var options = WebServiceFactory.DefaultOptions with
        {
            Id = WebServiceId,
        };

        var webService = WebServiceFactory.Create(
            name: "api-gateway",
            tenantId: WebServiceTestData.TenantId,
            resourceGroupId: ResourceGroupId,
            isolationScopeId: IsolationScopeId,
            spec: spec,
            exposure: WebServiceExposure.Create(WebServiceExposureMode.Public),
            options: options);
        return webService.ToKubernetes(
            "pole-apps",
            ResourceDeploymentIngressConfiguration.Create(
                "nginx-private",
                "pole-private-issuer",
                "example.com",
                ["api.example.com", "api.example.net"]),
            new ResourceDeploymentComputeConfiguration(
                "507f1f77bcf86cd799439035",
                DeploymentTargetId: "507f1f77bcf86cd799439036",
                DisplayName: "Web workloads",
                new ResourceDeploymentComputeResourceValues(1000, 256),
                new ResourceDeploymentComputeResourceValues(2000, 512),
                ComputeArchitecture.Any,
                ExtendedResources:
                [
                    new ResourceDeploymentExtendedResource("nvidia.com/gpu", 1),
                ],
                NodeSelector:
                [
                    new ResourceDeploymentNodeSelector("kubernetes.io/os", "linux"),
                ],
                RequiredNodeAffinity: [],
                PreferredNodeAffinity: [],
                Tolerations: [],
                RuntimeClassName: "workload-runtime"),
            fixedReplicas: 2,
            new WorkloadIdentityLabels(
                webService.TenantId,
                webService.ResourceGroupId,
                "scope-44",
                "cell-44",
                "target-44",
                "WebService",
                webService.Id,
                "deployment-44"));
    }
}
