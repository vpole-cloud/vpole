// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Security;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Functions.Protocol;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Functions.Tests;

[Trait("Layer", "Manifest")]
[Trait("Concern", "Rendering")]
[Trait("Scope", "ManifestOnly")]
[Trait("Feature", "Functions")]
public sealed class FunctionRevisionManifestTests
{
    [Fact]
    public void Manifest_rejects_unresolved_logical_secret_references()
    {
        Assert.Throws<InvalidOperationException>(() => CreateSubject().ToDeployment());
    }

    [Fact]
    public void Deployment_is_revision_specific_zero_scaled_and_hardened()
    {
        var subject = CreateSubject();

        var deployment = subject.ToDeployment(
            secretProjections: new Dictionary<string, FunctionSecretProjection>
                { ["API_KEY"] = new("function-secrets", "API_KEY") });
        var pod = deployment.Spec.Template.Spec;
        var container = Assert.Single(pod.Containers);

        Assert.Equal(
            container.Name,
            Assert.Single(Assert.IsType<NamedContainerLogs>(FunctionTelemetry.Resource.Sources.Logs).Containers));
        Assert.Equal("fn-507f1f77bcf86cd799439011-r3", deployment.Metadata.Name);
        Assert.Equal("pole-tenant-rg", deployment.Metadata.NamespaceProperty);
        Assert.Equal(0, deployment.Spec.Replicas);
        Assert.Equal("0", deployment.Metadata.Annotations[FunctionRevisionInKubernetes.ScaleGenerationAnnotation]);
        Assert.Equal(1, deployment.Spec.RevisionHistoryLimit);
        Assert.Equal("Recreate", deployment.Spec.Strategy.Type);
        Assert.Equal(subject.App.Id, deployment.Metadata.Labels["vpole.cloud/function-app-id"]);
        Assert.Equal(subject.Revision.Id, deployment.Metadata.Labels["vpole.cloud/function-revision-id"]);
        Assert.Equal("function-app", deployment.Metadata.Labels["vpole.cloud/resource-type"]);
        Assert.Equal(
            subject.Placement.IsolationScopeId,
            deployment.Spec.Template.Metadata.Labels["vpole.cloud/isolation-scope-id"]);
        Assert.Equal(
            subject.Placement.ResourceDeploymentId,
            deployment.Spec.Template.Metadata.Labels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(subject.App.TenantId, deployment.Spec.Template.Metadata.Labels["vpole.cloud/tenant-id"]);
        Assert.Equal(
            subject.Placement.RuntimeCellId,
            deployment.Spec.Template.Metadata.Labels["vpole.cloud/runtime-cell-id"]);
        Assert.Equal(deployment.Spec.Template.Metadata.Labels, subject.ToService().Metadata.Labels);
        Assert.Equal(
            deployment.Spec.Selector.MatchLabels,
            deployment.Spec
                .Template
                .Metadata
                .Labels
                .Where(pair => deployment.Spec.Selector.MatchLabels.ContainsKey(pair.Key))
                .ToDictionary());

        Assert.Equal("registry.example/team/functions@sha256:abcdef", container.Image);
        Assert.Equal("Always", container.ImagePullPolicy);
        Assert.Equal("function-pull-secret", Assert.Single(pod.ImagePullSecrets).Name);
        Assert.Equal(FunctionRevisionInKubernetes.AgentPort, Assert.Single(container.Ports).ContainerPort);
        Assert.Equal(PoleFunctionProtocol.LivenessPath, container.StartupProbe.HttpGet.Path);
        Assert.Equal(PoleFunctionProtocol.LivenessPath, container.LivenessProbe.HttpGet.Path);
        Assert.Equal(PoleFunctionProtocol.ReadinessPath, container.ReadinessProbe.HttpGet.Path);
        Assert.Equal("250m", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", container.Resources.Requests["memory"].ToString());
        Assert.Equal("500m", container.Resources.Limits["cpu"].ToString());
        Assert.Equal("512Mi", container.Resources.Limits["memory"].ToString());

        Assert.False(pod.AutomountServiceAccountToken);
        Assert.False(pod.EnableServiceLinks);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal("RuntimeDefault", pod.SecurityContext.SeccompProfile.Type);
        Assert.True(container.SecurityContext.RunAsNonRoot);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.True(container.SecurityContext.ReadOnlyRootFilesystem);
        Assert.Contains("ALL", container.SecurityContext.Capabilities.Drop);
        Assert.Equal("/tmp", Assert.Single(container.VolumeMounts).MountPath);
        Assert.NotNull(Assert.Single(pod.Volumes).EmptyDir);
    }

    [Fact]
    public void Compute_profile_decides_where_the_pods_run_and_the_revision_their_cpu_and_memory()
    {
        var pool = new ResourceDeploymentNodeAffinityTerm(
        [
            new ResourceDeploymentNodeAffinityExpression("vpole.cloud/pool", ComputeNodeAffinityOperator.In, ["gpu"])
        ]);

        var pod = PodOf(
            DeploymentPlacements.Compute with
            {
                Requests = new ResourceDeploymentComputeResourceValues(4000, 8192),
                Limits = new ResourceDeploymentComputeResourceValues(8000, 16384),
                Architecture = ComputeArchitecture.Arm64,
                ExtendedResources = [new ResourceDeploymentExtendedResource("nvidia.com/gpu", 2)],
                NodeSelector = [new ResourceDeploymentNodeSelector("kubernetes.io/os", "linux")],
                RequiredNodeAffinity = [pool],
                PreferredNodeAffinity = [new ResourceDeploymentPreferredNodeAffinityTerm(50, pool)],
                Tolerations =
                [
                    new ResourceDeploymentToleration(
                        "workload",
                        ComputeTolerationOperator.Equal,
                        "gpu",
                        ComputeTaintEffect.NoExecute,
                        60),
                ],
                RuntimeClassName = "nvidia",
            });

        AssertResources(
            pod,
            requests: "cpu=250m, memory=256Mi, nvidia.com/gpu=2",
            limits: "cpu=500m, memory=512Mi, nvidia.com/gpu=2");
        Assert.Equal(
            new Dictionary<string, string> { ["kubernetes.io/arch"] = "arm64", ["kubernetes.io/os"] = "linux" },
            pod.NodeSelector);
        var affinity = pod.Affinity.NodeAffinity;
        var required = Assert.Single(affinity.RequiredDuringSchedulingIgnoredDuringExecution.NodeSelectorTerms);
        var preferred = Assert.Single(affinity.PreferredDuringSchedulingIgnoredDuringExecution);
        Assert.Equal(50, preferred.Weight);
        Assert.All(
            [required, preferred.Preference],
            term =>
            {
                var expression = Assert.Single(term.MatchExpressions);
                Assert.Equal("vpole.cloud/pool", expression.Key);
                Assert.Equal("In", expression.OperatorProperty);
                Assert.Equal(["gpu"], expression.Values);
            });
        var toleration = Assert.Single(pod.Tolerations);
        Assert.Equal(
            ("workload", "Equal", "gpu", "NoExecute", 60L),
            (toleration.Key, toleration.OperatorProperty, toleration.Value, toleration.Effect,
                toleration.TolerationSeconds));
        Assert.Equal("nvidia", pod.RuntimeClassName);
    }

    [Fact]
    public void Compute_profile_without_special_settings_adds_nothing_to_the_pods()
    {
        var pod = PodOf(DeploymentPlacements.Compute);

        AssertResources(pod, requests: "cpu=250m, memory=256Mi", limits: "cpu=500m, memory=512Mi");
        Assert.Null(pod.NodeSelector);
        Assert.Null(pod.Affinity);
        Assert.Null(pod.Tolerations);
        Assert.Null(pod.RuntimeClassName);
    }

    [Fact]
    public void Wait_for_the_network_policy_comes_before_the_function_and_gets_nothing_of_it()
    {
        var secrets = new Dictionary<string, FunctionSecretProjection>
            { ["API_KEY"] = new("function-secrets", "API_KEY") };

        var pod = CreateSubject()
            .ToDeployment(secretProjections: secrets, networkPolicyWaitImage: NetworkPolicyWait.DefaultImage)
            .Spec
            .Template
            .Spec;

        var wait = Assert.Single(pod.InitContainers);
        Assert.Equal((NetworkPolicyWait.WorkloadContainer, NetworkPolicyWait.DefaultImage), (wait.Name, wait.Image));
        Assert.Null(wait.Env);
        Assert.Null(wait.EnvFrom);
        Assert.Null(wait.VolumeMounts);
        Assert.True(wait.SecurityContext.RunAsUser > 0);
        Assert.Null(CreateSubject().ToDeployment(secretProjections: secrets).Spec.Template.Spec.InitContainers);
    }

    [Fact]
    public void Deployment_maps_runtime_identity_concurrency_config_and_secret_references()
    {
        var subject = CreateSubject();
        var environment = Assert
            .Single(
                subject.ToDeployment(
                        secretProjections: new Dictionary<string, FunctionSecretProjection>
                            { ["API_KEY"] = new("function-secrets", "API_KEY") })
                    .Spec.Template.Spec.Containers)
            .Env
            .ToDictionary(item => item.Name);

        Assert.Equal(subject.App.Id, environment["PoleFunctions__FunctionAppId"].Value);
        Assert.Equal(subject.Revision.Id, environment["PoleFunctions__RevisionId"].Value);
        Assert.Equal(subject.App.TenantId, environment["PoleFunctions__TenantId"].Value);
        Assert.Equal("8", environment["PoleFunctions__MaxConcurrencyPerInstance"].Value);
        Assert.Equal("4", environment["PoleFunctions__HandlerConcurrencyPerInstance__webhook"].Value);
        Assert.Equal("Debug", environment["LOG_LEVEL"].Value);
        Assert.Equal("function-secrets", environment["API_KEY"].ValueFrom.SecretKeyRef.Name);
        Assert.Equal("API_KEY", environment["API_KEY"].ValueFrom.SecretKeyRef.Key);
    }

    [Fact]
    public void Deployment_names_the_app_and_its_ids_for_OpenTelemetry()
    {
        var subject = CreateSubject();

        var environment = TelemetryEnvironment(subject);

        Assert.Equal(subject.App.Name, environment["OTEL_SERVICE_NAME"]);
        Assert.Equal(
            $"vpole.tenant.id={subject.App.TenantId},vpole.resource_group.id={subject.App.ResourceGroupId}," +
            $"vpole.resource.id={subject.App.Id}," +
            $"vpole.resource_deployment.id={subject.Placement.ResourceDeploymentId}",
            environment["OTEL_RESOURCE_ATTRIBUTES"]);
    }

    [Fact]
    public void OpenTelemetry_variables_of_the_user_win()
    {
        var subject = CreateSubject();
        var spec = subject.Revision.Spec;
        var environment = TelemetryEnvironment(
            subject with
            {
                Revision = subject.Revision with
                {
                    Spec = spec with
                    {
                        Configuration = spec.Configuration with
                        {
                            EnvironmentVariables
                            = spec.Configuration.EnvironmentVariables.SetItem("OTEL_SERVICE_NAME", "mine"),
                        },
                    },
                },
            });

        Assert.Equal("mine", environment["OTEL_SERVICE_NAME"]);
        Assert.Contains("OTEL_RESOURCE_ATTRIBUTES", environment.Keys);
    }

    [Fact]
    public void Deployment_sends_OTLP_to_the_collector_when_the_way_is_open()
    {
        var subject = CreateSubject();

        var environment = TelemetryEnvironment(subject, "receiver.monitoring.svc");

        Assert.Equal("http://receiver.monitoring.svc:4318", environment["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        Assert.Equal(
            $"x-vpole-deployment={subject.Placement.ResourceDeploymentId}",
            environment["OTEL_EXPORTER_OTLP_HEADERS"]);
        Assert.DoesNotContain("OTEL_EXPORTER_OTLP_ENDPOINT", TelemetryEnvironment(subject).Keys);
    }

    private static Dictionary<string, string> TelemetryEnvironment(
        FunctionRevisionInKubernetes subject,
        string? telemetryReceiverHost = null) => Assert
        .Single(
            subject.ToDeployment(
                    secretProjections: new Dictionary<string, FunctionSecretProjection>
                        { ["API_KEY"] = new("function-secrets", "API_KEY") },
                    telemetryReceiverHost: telemetryReceiverHost)
                .Spec.Template.Spec.Containers)
        .Env
        .Where(item => item.Name.StartsWith("OTEL_", StringComparison.Ordinal))
        .ToDictionary(item => item.Name, item => item.Value);

    [Fact]
    public void Deployment_injects_only_public_runtime_trust_and_pod_identity()
    {
        var subject = CreateSubject();
        var trust = new FunctionAgentTrustBundle(
            "pole-runtime",
            "pole-agent",
            [new FunctionAgentTrustedKey("key-1", "public-spki")]);

        var environment = Assert
            .Single(
                subject.ToDeployment(
                        trust,
                        new Dictionary<string, FunctionSecretProjection>
                            { ["API_KEY"] = new("function-secrets", "API_KEY") })
                    .Spec.Template.Spec.Containers)
            .Env
            .ToDictionary(item => item.Name);

        Assert.Equal("pole-runtime", environment["PoleFunctions__AgentAuthentication__Issuer"].Value);
        Assert.Equal("pole-agent", environment["PoleFunctions__AgentAuthentication__Audience"].Value);
        Assert.Equal(
            "metadata.uid",
            environment["PoleFunctions__AgentAuthentication__TargetUid"].ValueFrom.FieldRef.FieldPath);
        Assert.Equal("key-1", environment["PoleFunctions__AgentAuthentication__TrustedKeys__0__KeyId"].Value);
        Assert.Equal(
            "public-spki",
            environment["PoleFunctions__AgentAuthentication__TrustedKeys__0__SubjectPublicKeyInfoBase64"].Value);
        Assert.DoesNotContain(environment.Keys, key => key.Contains("Private", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Service_is_cluster_internal_and_selects_only_the_revision()
    {
        var subject = CreateSubject();

        var service = subject.ToService();

        Assert.Equal("fn-507f1f77bcf86cd799439011-r3-agent", service.Metadata.Name);
        Assert.Equal("ClusterIP", service.Spec.Type);
        Assert.False(service.Spec.PublishNotReadyAddresses);
        Assert.Equal(subject.App.Id, service.Spec.Selector["vpole.cloud/function-app-id"]);
        Assert.Equal(subject.Revision.Id, service.Spec.Selector["vpole.cloud/function-revision-id"]);
        var port = Assert.Single(service.Spec.Ports);
        Assert.Equal(FunctionRevisionInKubernetes.AgentPort, port.Port);
        Assert.Equal(FunctionRevisionInKubernetes.AgentPort.ToString(), port.TargetPort.Value);
    }

    [Fact]
    public void Resource_name_is_dns_safe_and_bounded()
    {
        var name = FunctionRevisionInKubernetes.BuildResourceName(
            "507F1F77BCF86CD799439011-extra-data-that-must-not-leak-into-the-name",
            12345);

        Assert.Equal("fn-507f1f77bcf86cd799439011-r12345", name);
        Assert.True(name.Length <= 63);
    }

    private static V1PodSpec PodOf(ResourceDeploymentComputeConfiguration compute)
    {
        var subject = CreateSubject();
        return (subject with { Placement = subject.Placement with { Compute = compute } }).ToDeployment(
                secretProjections: new Dictionary<string, FunctionSecretProjection>
                    { ["API_KEY"] = new("function-secrets", "API_KEY") })
            .Spec.Template.Spec;
    }

    private static void AssertResources(
        V1PodSpec pod,
        string requests,
        string limits)
    {
        var resources = Assert.Single(pod.Containers).Resources;
        Assert.Equal(requests, Text(resources.Requests));
        Assert.Equal(limits, Text(resources.Limits));

        static string Text(IDictionary<string, ResourceQuantity> values) => string.Join(
            ", ",
            values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    }

    private static FunctionRevisionInKubernetes CreateSubject()
    {
        var now = DateTimeOffset.Parse("2026-07-17T10:00:00Z");
        var spec = new FunctionRevisionSpecInput(
            new FunctionImage("registry.example", "team/functions", "v3", "sha256:abcdef", "function-pull-secret"),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty.Add("LOG_LEVEL", "Debug"),
                ImmutableDictionary<string, FunctionSecretReference>.Empty.Add(
                    "API_KEY",
                    new FunctionSecretReference("507f1f77bcf86cd799439099", "api-key"))),
            new FunctionResources(new FunctionResourceValues(250, 256), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
            [
                new FunctionHandlerSpec(
                    "webhook",
                    4,
                    new HttpFunctionTriggerSpec("", "orders/{id}", ["POST"], FunctionExposure.Public)),
            ],
            InternetAccess: false);
        var created = FunctionAppFactory.Create(
            "507f1f77bcf86cd799439011",
            "resource-group-1",
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439091",
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093"),
            "order-functions",
            "orders",
            spec,
            [],
            now);
        var app = created.FunctionApp with
        {
            Id = "507f1f77bcf86cd799439011",
        };
        var revision = created.Revision with
        {
            Id = "507f1f77bcf86cd799439012",
            FunctionAppId = app.Id,
            RevisionNumber = 3,
        };
        return new FunctionRevisionInKubernetes(
            app,
            revision,
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "pole-tenant-rg",
                "507f1f77bcf86cd799439044",
                DeploymentPlacements.Compute));
    }
}
