// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class ResourceEgressPolicyTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string Namespace = "pole-egress-test";
    private static readonly ResourceTypeId ResourceType = ResourceTypeId.Create("pole/postgres");
    private const string PolicyName = $"pole-egress-{DeploymentId}";

    private static readonly ResourceEgressRules DatabaseRules = new(
        [NetworkPort.Create(5432)],
        [DeploymentTargetNetworkDestinationsDto.KubernetesApiName],
        [DeploymentTargetNetworkDestinationsDto.BackupStorageName],
        InternetAccess: false);

    private static readonly ResourceEgressRules InternetRules = ResourceEgressRules.None with { InternetAccess = true };

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace(Namespace).AddNamespace("default");
    private readonly PauseClock _clock = new();
    private int _setUpReplacements;
    private long _targetRevision = 1;
    private ResourceDeployment _deployment = Deployment();

    private DeploymentTargetNetworkDestinationsDto _destinations = Destinations(
        (DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
            new DeploymentTargetCidrNetworkDestinationDto(["192.0.2.10/32", "192.0.2.11/32"], [6443])));

    [Fact]
    public async Task Apply_OpensOnlyOwnPodsAndConfiguredDestinations()
    {
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);

        var spec = Policy().Spec;
        Assert.Equal(["Egress"], spec.PolicyTypes);
        Assert.Null(spec.Ingress);
        Assert.Equal(DeploymentId, spec.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(2, spec.Egress.Count);
        var peers = spec.Egress[0];
        Assert.Equal("5432", Assert.Single(peers.Ports).Port.Value);
        var peer = Assert.Single(peers.To);
        Assert.Null(peer.NamespaceSelector);
        Assert.Equal(DeploymentId, peer.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(TenantId, peer.PodSelector.MatchLabels["vpole.cloud/tenant-id"]);
        var kubernetesApi = spec.Egress[1];
        Assert.Equal("6443", Assert.Single(kubernetesApi.Ports).Port.Value);
        Assert.Equal(["192.0.2.10/32", "192.0.2.11/32"], kubernetesApi.To.Select(item => item.IpBlock.Cidr));
    }

    [Fact]
    public async Task Apply_WithoutRules_IgnoresConfiguredPlatformAddresses()
    {
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(ResourceEgressRules.None)).Value);

        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task Apply_AddsAConfiguredClusterDnsAddressForEveryWorkload()
    {
        _destinations = Destinations(
            (DeploymentTargetNetworkDestinationsDto.ClusterDnsName,
                new DeploymentTargetCidrNetworkDestinationDto(["169.254.20.10/32"], [53])));

        await ReconcileAsync(ResourceEgressRules.None);

        var dns = Assert.Single(Policy().Spec.Egress);
        Assert.Equal(["UDP", "TCP"], dns.Ports.Select(port => port.Protocol));
        Assert.Equal("169.254.20.10/32", Assert.Single(dns.To).IpBlock.Cidr);
    }

    [Fact]
    public async Task Apply_PodDestination_SelectsNamespaceAndLabelsTogether()
    {
        _destinations = _destinations with
        {
            Entries = _destinations.Entries.Add(
                DeploymentTargetNetworkDestinationsDto.BackupStorageName,
                new DeploymentTargetPodNetworkDestinationDto(
                    "storage",
                    ImmutableDictionary<string, string>.Empty.Add("app", "s3"),
                    [8333])),
        };

        await ReconcileAsync(DatabaseRules);

        var peer = Assert.Single(
            Assert.Single(Policy().Spec.Egress, rule => rule.Ports.Any(port => port.Port.Value == "8333")).To);
        Assert.Equal("storage", peer.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"]);
        Assert.Equal("s3", peer.PodSelector.MatchLabels["app"]);
    }

    [Fact]
    public async Task RemovedRequiredDestination_ClosesItAndReportsItsName()
    {
        await ReconcileAsync(DatabaseRules);
        _destinations = DeploymentTargetNetworkDestinationsDto.None;
        _targetRevision = 2;

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.Equal(
            DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
            Assert.IsType<ResourceEgressPolicyDestinationUnavailable>(outcome.Value).Destination);
        Assert.DoesNotContain(Policy().Spec.Egress, rule => rule.To.Any(peer => peer.IpBlock is not null));
    }

    [Fact]
    public async Task Delete_ClosesThePolicyEvenWhenTheDestinationIsMissing()
    {
        await ReconcileAsync(DatabaseRules);
        _destinations = DeploymentTargetNetworkDestinationsDto.None;
        _deployment = _deployment.RequestDeletion(new DateTime(2026, 9, 27, 10, 1, 0, DateTimeKind.Utc));

        Assert.IsType<ResourceEgressPolicyNotApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.NotEmpty(Policy().Spec.Egress);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(null)).Value);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task SeveralPeerPorts_AreWrittenInOrder()
    {
        // The ports of a replicated SeaweedFS instance, out of order.
        int[] ports = [9333, 19333, 8333, 18444, 8888, 18888, 8444, 5432];

        await ReconcileAsync(ResourceEgressRules.None with { PeerTcpPorts = [.. ports.Select(NetworkPort.Create)] });

        var rule = Assert.Single(Policy().Spec.Egress);
        Assert.Equal(ports.Order().Select(port => $"{port}"), rule.Ports.Select(port => port.Port.Value));
    }

    [Fact]
    public async Task InternetAccess_ExcludesPrivateRangesAndTheOperatorsAddresses()
    {
        _destinations = Destinations(
            (DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
                new DeploymentTargetCidrNetworkDestinationDto(["10.1.2.3/32", "93.184.216.10/32"], [6443])),
            ("cluster-nodes", new DeploymentTargetCidrNetworkDestinationDto(["192.0.0.0/8", "2001:db8::/32"], [22])));
        SeedApiServer("IPv4", "10.0.0.2");

        await ReconcileAsync(InternetRules);

        var rule = Assert.Single(Policy().Spec.Egress);
        Assert.Null(rule.Ports);
        var block = Assert.Single(rule.To).IpBlock;
        Assert.Equal("0.0.0.0/0", block.Cidr);
        // 10.1.2.3/32 is already inside 10.0.0.0/8, and 2001:db8::/32 is not an IPv4 range.
        Assert.Equal(
            new[]
            {
                "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
                "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
                "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "168.63.129.16/32",
                "93.184.216.10/32", "192.0.0.0/8",
            }.Order(StringComparer.Ordinal),
            block.Except.Order(StringComparer.Ordinal));

        await ReconcileAsync(ResourceEgressRules.None);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task InternetAccess_ExcludesThePublicAddressesOfTheApiServer()
    {
        // 93.184.216.10 is already inside a range that the operator lists, and a private address is never open.
        _destinations = Destinations(
            ("cluster-nodes", new DeploymentTargetCidrNetworkDestinationDto(["93.184.216.0/24"], [22])));
        SeedApiServer("IPv4", "8.8.4.4", "8.8.8.8", "93.184.216.10", "10.0.0.2");
        SeedApiServer("IPv6", "2001:4860:4860::8888");

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(InternetRules)).Value);

        Assert.Equal(["8.8.4.4/32", "8.8.8.8/32", "93.184.216.0/24"], ExcludedPublicRanges());
    }

    [Fact]
    public async Task ChangedAddressOfTheApiServer_IsExcludedByTheNextCheck()
    {
        SeedApiServer("IPv4", "8.8.4.4");
        await ReconcileAsync(InternetRules);
        _api.Delete<V1EndpointSlice>("default", "kubernetes-ipv4");
        SeedApiServer("IPv4", "8.8.8.8");

        await ReconcileAsync(InternetRules);
        var replacements = Replacements;
        await ReconcileAsync(InternetRules);

        Assert.Equal(["8.8.8.8/32"], ExcludedPublicRanges());
        Assert.Equal(replacements, Replacements);
    }

    [Fact]
    public async Task ApiServerWithOnlyIPv6_NeedsNoExclusion()
    {
        SeedApiServer("IPv6", "2001:4860:4860::8888");

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(InternetRules)).Value);

        Assert.Empty(ExcludedPublicRanges());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(null, 4)]
    public async Task UnknownAddressOfTheApiServer_KeepsTheStoredPolicyAndIsReported(
        HttpStatusCode? refusal,
        int reads)
    {
        SeedApiServer("IPv4", "8.8.4.4");
        await ReconcileAsync(InternetRules);
        var replacements = Replacements;
        var earlier = AddressReads;
        if (refusal is { } status)
            _api.Fail(request => request.Is("list", "endpointslices"), status);
        else
            _api.Delete<V1EndpointSlice>("default", "kubernetes-ipv4");

        var outcome = await ReconcileAsync(InternetRules);

        Assert.IsType<ResourceEgressPolicyApiServerUnknown>(outcome.Value);
        Assert.Equal(["8.8.4.4/32"], ExcludedPublicRanges());
        Assert.Equal(replacements, Replacements);
        Assert.Equal(reads, AddressReads - earlier);
    }

    [Fact]
    public async Task ApiServerThatHasNotPublishedItsAddressYet_IsReadAgain()
    {
        var pauses = new List<TimeSpan>();
        _clock.Paused = pause =>
        {
            pauses.Add(pause);
            if (pauses.Count == 3)
                SeedApiServer("IPv4", "8.8.4.4");
        };

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(InternetRules)).Value);

        Assert.Equal(["8.8.4.4/32"], ExcludedPublicRanges());
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(2), 3), pauses);
    }

    [Fact]
    public async Task ApiServerThatNeverPublishesItsAddress_NeverOpensANewPolicy()
    {
        Assert.IsType<ResourceEgressPolicyApiServerUnknown>((await ReconcileAsync(InternetRules)).Value);

        Assert.Null(_api.Get<V1NetworkPolicy>(Namespace, PolicyName));
    }

    [Fact]
    public async Task UnreadableApiServerAddress_NeverOpensANewPolicy()
    {
        _api.Fail(request => request.Is("list", "endpointslices"), HttpStatusCode.Forbidden);

        Assert.IsType<ResourceEgressPolicyApiServerUnknown>((await ReconcileAsync(InternetRules)).Value);

        Assert.Null(_api.Get<V1NetworkPolicy>(Namespace, PolicyName));
    }

    [Fact]
    public async Task UnavailableKubernetes_IsNotReportedAsAMissingRight()
    {
        _api.Fail(request => request.Is("list", "endpointslices"), HttpStatusCode.InternalServerError);

        Assert.False(
            Assert.IsType<ResourceEgressPolicyNotApplied>((await ReconcileAsync(InternetRules)).Value)
                .OwnershipConflict);
    }

    [Fact]
    public async Task RulesWithoutInternetAccess_DoNotNeedTheAddressOfTheApiServer()
    {
        _api.Fail(request => request.Is("list", "endpointslices"), HttpStatusCode.Forbidden);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(null)).Value);
    }

    [Fact]
    public async Task NewPolicy_IsCreatedClosedAndOpenedByASecondWrite()
    {
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);

        var created = Assert.Single(_api.Requests, request => request.Is("create", "networkpolicies"));
        Assert.Empty(created.Json!["spec"]!["egress"]?.AsArray() ?? []);
        var opened = Assert.Single(_api.Requests, request => request.Is("update", "networkpolicies"));
        Assert.Equal(2, opened.Json!["spec"]!["egress"]!.AsArray().Count);
        Assert.NotNull(opened.Json!["metadata"]!["resourceVersion"]);
        Assert.Equal(2, Policy().Spec.Egress.Count);
    }

    [Fact]
    public async Task NewPolicyWithoutRules_NeedsOneWrite()
    {
        await ReconcileAsync(ResourceEgressRules.None);

        Assert.Single(_api.Requests, request => request.Is("create", "networkpolicies"));
        Assert.Equal(0, Replacements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateThatArrivesAfterTheDeletion_NeverOpensAndLeavesNothing(bool withoutRules)
    {
        var gate = _api.Gate(request => request.Is("create", "networkpolicies"));
        var late = ReconcileAsync(withoutRules ? ResourceEgressRules.None : DatabaseRules);
        await gate.Reached;
        RequestDeletion();
        gate.Release();

        Assert.IsType<ResourceEgressPolicyNotApplied>((await late).Value);

        Assert.Empty(_api.List<V1NetworkPolicy>(Namespace));
        Assert.Equal(0, Replacements);
    }

    [Fact]
    public async Task CreateThatArrivesAfterTheDeletion_LeavesAnEmptyPolicyWhenItsRemovalFails()
    {
        _api.Fail(request => request.Is("delete", "networkpolicies"), HttpStatusCode.InternalServerError);
        var gate = _api.Gate(request => request.Is("create", "networkpolicies"));
        var late = ReconcileAsync(DatabaseRules);
        await gate.Reached;
        RequestDeletion();
        gate.Release();

        Assert.IsType<ResourceEgressPolicyNotApplied>((await late).Value);

        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task CreateThatArrivesAfterTheDeletion_KeepsAPolicyThatChangedMeanwhile()
    {
        var create = _api.Gate(
            request => request.Is("create", "networkpolicies"),
            FakeKubernetesGatePoint.AfterHandling);
        var late = ReconcileAsync(DatabaseRules);
        await create.Reached;
        RequestDeletion();
        _api.Modify<V1NetworkPolicy>(
            Namespace,
            PolicyName,
            policy => policy.Metadata.Labels["example.com/extra"] = "yes");
        create.Release();

        Assert.IsType<ResourceEgressPolicyNotApplied>((await late).Value);

        Assert.Equal("yes", Policy().Metadata.Labels["example.com/extra"]);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task CreateThatArrivesAfterANewerTargetRevision_LeavesTheClosedPolicyToIt()
    {
        var gate = _api.Gate(request => request.Is("create", "networkpolicies"));
        var late = ReconcileAsync(DatabaseRules);
        await gate.Reached;
        _targetRevision = 2;
        gate.Release();

        Assert.IsType<ResourceEgressPolicyNotApplied>((await late).Value);
        Assert.Empty(Policy().Spec.Egress ?? []);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.Equal(2, Policy().Spec.Egress.Count);
    }

    [Fact]
    public async Task FailureBeforeTheOpeningWrite_IsRepairedByTheNextCheck()
    {
        _api.Fail(request => request.Is("update", "networkpolicies"), HttpStatusCode.InternalServerError);

        Assert.IsType<ResourceEgressPolicyNotApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.Empty(Policy().Spec.Egress ?? []);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.Equal(2, Policy().Spec.Egress.Count);
    }

    [Fact]
    public async Task Closing_DoesNotCreateAMissingPolicy()
    {
        RequestDeletion();

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(null)).Value);

        Assert.DoesNotContain(_api.Requests, request => request.Is("create", "networkpolicies"));
        Assert.Empty(_api.List<V1NetworkPolicy>(Namespace));
    }

    [Fact]
    public async Task UnchangedPolicy_IsNotWrittenAgain()
    {
        await SetUpPolicyAsync(DatabaseRules);
        await ReconcileAsync(DatabaseRules);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);

        Assert.Equal(0, Replacements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedPolicyWithoutRules_IsNotWrittenAgain(bool closing)
    {
        var rules = closing ? null : ResourceEgressRules.None;
        await SetUpPolicyAsync(ResourceEgressRules.None);
        // The API server returns an empty list of rules as a missing one.
        _api.Modify<V1NetworkPolicy>(Namespace, PolicyName, policy => policy.Spec.Egress = null);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(rules)).Value);

        Assert.Equal(0, Replacements);
    }

    [Fact]
    public async Task UnchangedPolicy_StillReportsAMissingDestination()
    {
        _destinations = DeploymentTargetNetworkDestinationsDto.None;
        await SetUpPolicyAsync(DatabaseRules);

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.IsType<ResourceEgressPolicyDestinationUnavailable>(outcome.Value);
        Assert.Equal(0, Replacements);
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("missing-rule")]
    [InlineData("no-rules")]
    [InlineData("rule-order")]
    [InlineData("ingress-rule")]
    [InlineData("port")]
    [InlineData("port-range")]
    [InlineData("protocol")]
    [InlineData("no-protocol")]
    [InlineData("no-ports")]
    [InlineData("peer")]
    [InlineData("empty-peers")]
    [InlineData("policy-types")]
    [InlineData("no-policy-types")]
    [InlineData("selector")]
    [InlineData("selector-expression")]
    [InlineData("extra-label")]
    [InlineData("extra-annotation")]
    [InlineData("older-generation")]
    [InlineData("older-target-revision")]
    [InlineData("owner")]
    [InlineData("finalizer")]
    [InlineData("unknown-spec-field")]
    [InlineData("unknown-rule-field")]
    [InlineData("unknown-metadata-field")]
    [InlineData("unknown-field")]
    public async Task AnyDifference_IsRepairedWithOneWrite(string difference)
    {
        _targetRevision = 2;
        await SetUpPolicyAsync(DatabaseRules);
        var expected = Stored();
        ChangeStored(difference);
        Assert.False(JsonNode.DeepEquals(expected, Stored()));

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);

        Assert.Equal(1, Replacements);
        Assert.True(JsonNode.DeepEquals(expected, Stored()));
    }

    [Fact]
    public async Task ClosingRequest_ReplacesAnOpenPolicyOfTheSameRevision()
    {
        await SetUpPolicyAsync(DatabaseRules);
        Assert.NotEmpty(Policy().Spec.Egress);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(null)).Value);

        Assert.Equal(1, Replacements);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("newer-generation")]
    [InlineData("newer-target-revision")]
    public async Task EqualRules_DoNotHideAForeignOrNewerPolicy(string difference)
    {
        await SetUpPolicyAsync(DatabaseRules);
        ChangeStored(difference);

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.Equal(
            difference == "foreign",
            Assert.IsType<ResourceEgressPolicyNotApplied>(outcome.Value).OwnershipConflict);
        Assert.Equal(0, Replacements);
    }

    [Fact]
    public async Task DeploymentDeletedDuringTheRead_IsNotReportedAsApplied()
    {
        await SetUpPolicyAsync(DatabaseRules);
        var gate = _api.Gate(request => request.Method == "GET");
        var check = ReconcileAsync(DatabaseRules);
        await gate.Reached;
        _deployment = _deployment.RequestDeletion(new DateTime(2026, 9, 27, 10, 1, 0, DateTimeKind.Utc));
        gate.Release();

        Assert.IsType<ResourceEgressPolicyNotApplied>((await check).Value);
        Assert.Equal(0, Replacements);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task UnreadableAnswer_IsNeverTakenForAnUnchangedPolicy(string body)
    {
        await SetUpPolicyAsync(DatabaseRules);
        _api.Respond(request => request.Method == "GET", HttpStatusCode.OK, body);

        Assert.IsType<ResourceEgressPolicyNotApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.Equal(0, Replacements);
    }

    [Fact]
    public async Task ForeignPolicyWithReservedName_IsNeverReplaced()
    {
        _api.Seed(
            new V1NetworkPolicy
            {
                ApiVersion = "networking.k8s.io/v1",
                Kind = "NetworkPolicy",
                Metadata = new V1ObjectMeta { Name = PolicyName, NamespaceProperty = Namespace },
                Spec = new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Ingress"] },
            });

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.True(Assert.IsType<ResourceEgressPolicyNotApplied>(outcome.Value).OwnershipConflict);
        Assert.Equal(["Ingress"], Policy().Spec.PolicyTypes);
    }

    [Fact]
    public async Task KubernetesFailure_IsRetryable()
    {
        _api.Fail(
            request => request.Path.EndsWith("/networkpolicies", StringComparison.Ordinal),
            HttpStatusCode.Forbidden);

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.False(Assert.IsType<ResourceEgressPolicyNotApplied>(outcome.Value).OwnershipConflict);
    }

    private void RequestDeletion() =>
        _deployment = _deployment.RequestDeletion(new DateTime(2026, 9, 27, 10, 1, 0, DateTimeKind.Utc));

    /// <summary>The replacing writes since the policy was set up.</summary>
    private int Replacements => _api.Requests.Count(request => request.Method == "PUT") - _setUpReplacements;

    private async Task SetUpPolicyAsync(ResourceEgressRules rules)
    {
        await ReconcileAsync(rules);
        _setUpReplacements = Replacements;
    }

    /// <summary>The stored policy without the values that the API server changes on every write.</summary>
    private JsonNode Stored()
    {
        var policy = _api.Modify("networking.k8s.io/v1", "networkpolicies", Namespace, PolicyName, _ => { })!;
        policy["metadata"]!.AsObject().Remove("resourceVersion");
        policy["metadata"]!.AsObject().Remove("generation");
        return policy;
    }

    private void ChangeStored(string difference) => _api.Modify(
        "networking.k8s.io/v1",
        "networkpolicies",
        Namespace,
        PolicyName,
        policy => Change(policy, difference));

    private static void Change(JsonObject policy, string difference)
    {
        var metadata = policy["metadata"]!;
        var annotations = metadata["annotations"]!;
        var spec = policy["spec"]!;
        var egress = spec["egress"]!.AsArray();
        var port = egress[0]!["ports"]![0]!;
        switch (difference)
        {
            case "rule":
                egress.Add(new JsonObject());
                break;
            case "missing-rule":
                egress.RemoveAt(1);
                break;
            case "no-rules":
                spec.AsObject().Remove("egress");
                break;
            case "rule-order":
                spec["egress"] = new JsonArray(egress[1]!.DeepClone(), egress[0]!.DeepClone());
                break;
            case "ingress-rule":
                spec["ingress"] = new JsonArray(new JsonObject());
                break;
            case "port":
                port["port"] = 5433;
                break;
            case "port-range":
                port["endPort"] = 65535;
                break;
            case "protocol":
                port["protocol"] = "UDP";
                break;
            case "no-protocol":
                port.AsObject().Remove("protocol");
                break;
            case "no-ports":
                egress[0]!.AsObject().Remove("ports");
                break;
            case "peer":
                egress[1]!["to"]![0]!["ipBlock"]!["cidr"] = "0.0.0.0/0";
                break;
            case "empty-peers":
                egress[0]!["to"] = new JsonArray();
                break;
            case "policy-types":
                spec["policyTypes"] = new JsonArray("Ingress", "Egress");
                break;
            case "no-policy-types":
                spec.AsObject().Remove("policyTypes");
                break;
            case "selector":
                spec["podSelector"] = new JsonObject();
                break;
            case "selector-expression":
                spec["podSelector"]!["matchExpressions"] = new JsonArray(
                    new JsonObject { ["key"] = "app", ["operator"] = "DoesNotExist" });
                break;
            case "extra-label":
                metadata["labels"]!["example.com/extra"] = "yes";
                break;
            case "extra-annotation":
                annotations["example.com/extra"] = "yes";
                break;
            case "older-generation":
                annotations[PoleMetadataKeys.DeploymentGeneration] = "0";
                break;
            case "newer-generation":
                annotations[PoleMetadataKeys.DeploymentGeneration] = "99";
                break;
            case "older-target-revision":
                annotations[ResourcePolicyMetadata.TargetConfigurationRevisionAnnotation] = "1";
                break;
            case "newer-target-revision":
                annotations[ResourcePolicyMetadata.TargetConfigurationRevisionAnnotation] = "99";
                break;
            case "foreign":
                metadata["labels"]![ResourcePolicyMetadata.PolicyPurposeLabel] = "foreign";
                break;
            case "owner":
                metadata["ownerReferences"] = new JsonArray(
                    new JsonObject
                        { ["apiVersion"] = "v1", ["kind"] = "ConfigMap", ["name"] = "owner", ["uid"] = "uid" });
                break;
            case "finalizer":
                metadata["finalizers"] = new JsonArray("example.com/keep");
                break;
            case "unknown-spec-field":
                spec["future"] = "x";
                break;
            case "unknown-rule-field":
                egress[0]!["future"] = "x";
                break;
            case "unknown-metadata-field":
                metadata["future"] = "x";
                break;
            case "unknown-field":
                policy["future"] = "x";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(difference), difference, null);
        }
    }

    private int AddressReads => _api.Requests.Count(request => request.Is("list", "endpointslices"));

    private void SeedApiServer(string addressType, params string[] addresses) => _api.Seed(
        new V1EndpointSlice
        {
            ApiVersion = "discovery.k8s.io/v1",
            Kind = "EndpointSlice",
            Metadata = new V1ObjectMeta
            {
                Name = $"kubernetes-{addressType.ToLowerInvariant()}",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string> { ["kubernetes.io/service-name"] = "kubernetes" },
            },
            AddressType = addressType,
            Endpoints = [.. addresses.Select(address => new V1Endpoint { Addresses = [address] })],
            Ports = [new Discoveryv1EndpointPort { Name = "https", Port = 6443, Protocol = "TCP" }],
        });

    /// <summary>The exclusions of the internet rule beyond the ranges that are never public.</summary>
    private IEnumerable<string> ExcludedPublicRanges() => Assert.Single(Assert.Single(Policy().Spec.Egress).To)
        .IpBlock
        .Except
        .Except(
            DeploymentTargetEgressRules.PublicIPv4(DeploymentTargetNetworkDestinationsDto.None)
                .To
                .Single()
                .IpBlock
                .Except);

    private V1NetworkPolicy Policy() => _api.Get<V1NetworkPolicy>(Namespace, PolicyName)!;

    private async Task<ReconcileResourceEgressPolicyOutcome> ReconcileAsync(ResourceEgressRules? rules)
    {
        using var kubernetes = _api.CreateClient();
        var provider = new FixedClientProvider(kubernetes);
        var subject = new KubernetesResourceEgressPolicyManager(
            new KubernetesResourcePolicyWriter(
                (_, _) => Task.FromResult<ResourceDeployment?>(_deployment),
                (_, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target()),
                (_, _) => Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(
                    new RuntimeCellIngressBaselineReady()),
                provider),
            provider,
            _clock);
        return await subject.InvokeAsync(
            new ResourceEgressPolicyRequest(
                new ResourcePolicyIdentity(
                    TenantId,
                    ResourceType,
                    _deployment.ResourceId,
                    DeploymentId,
                    RuntimeCellId,
                    TargetId,
                    Namespace,
                    _deployment.DesiredGeneration,
                    TargetWorkloadConfigurationRevision: 1),
                rules));
    }

    private static DeploymentTargetNetworkDestinationsDto Destinations(
        params (string Name, DeploymentTargetNetworkDestinationDto Destination)[] entries) => new(
        entries.ToImmutableDictionary(entry => entry.Name, entry => entry.Destination));

    private DeploymentTargetLookupDto Target() => new(
        TargetId,
        "Target",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            _targetRevision,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            _destinations),
        1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        HealthStatus: "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));

    private static ResourceDeployment Deployment()
    {
        var now = new DateTime(2026, 9, 27, 10, 0, 0, DateTimeKind.Utc);
        return ResourceDeploymentFactory.Create(
            TenantId,
            ResourceType,
            "507f1f77bcf86cd799439012",
            "507f1f77bcf86cd799439013",
            "507f1f77bcf86cd799439014",
            ResolvedResourcePlacement.Create(
                RuntimeCellId,
                TargetId,
                Namespace,
                runtimeCellGeneration: 1,
                targetWorkloadConfigurationRevision: 1,
                ingress: null,
                storage: null,
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with { Id = DeploymentId, CreatedAtUtc = now });
    }

    private sealed class FixedClientProvider(
        IKubernetes kubernetes
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(kubernetes);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(kubernetes);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A persisted target is required.");
    }

    /// <summary>Ends every pause at once and reports its length.</summary>
    private sealed class PauseClock : TimeProvider
    {
        public Action<TimeSpan>? Paused { get; set; }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            Paused?.Invoke(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
