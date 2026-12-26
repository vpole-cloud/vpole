// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using MongoDB.Bson;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Core.Kubernetes;
using Pole.ResultType;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

/// <summary>A cell is checked by its own verification and by everything that is deployed to it.</summary>
public sealed class RuntimeCellConcurrentChecksTests
{
    private const string Ingress = RuntimeCellNetworkPolicyManifestBuilder.Name;
    private const string Egress = RuntimeCellNetworkPolicyManifestBuilder.EgressName;

    private readonly FakeKubernetesApi _api = new();

    private readonly RuntimeCell _cell = RuntimeCellFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        "cell-namespace",
        RuntimeCellFactory.DefaultOptions with { Id = ObjectId.GenerateNewId().ToString() });

    [Fact]
    public async Task Correct_policies_are_not_written_again()
    {
        await CheckAsync();

        Assert.IsType<Unit>(await CheckAsync());

        Assert.DoesNotContain(_api.Requests, request => request.Method == "PUT");
    }

    public static TheoryData<string, string> Differences =>
        new()
        {
            { Ingress, "ingress-rule" },
            { Ingress, "pod-selector" },
            { Ingress, "policy-types" },
            { Ingress, "no-policy-types" },
            { Ingress, "label" },
            { Ingress, "annotation" },
            { Ingress, "owner" },
            { Egress, "ingress-rule" },
            { Egress, "egress-rule" },
            { Egress, "no-egress" },
            { Egress, "port" },
            { Egress, "port-range" },
            { Egress, "peer" },
        };

    [Theory]
    [MemberData(nameof(Differences))]
    public async Task Any_difference_is_repaired(string name, string difference)
    {
        await CheckAsync();
        _api.Modify<V1NetworkPolicy>(_cell.KubernetesNamespace, name, policy => Change(policy, difference));
        Assert.False(Stored(name).Matches(Desired(name)));

        Assert.IsType<Unit>(await CheckAsync());

        Assert.True(Stored(name).Matches(Desired(name)));
        Assert.Single(_api.Requests, request => request.Method == "PUT");
    }

    [Fact]
    public async Task Two_checks_that_repair_one_policy_both_succeed()
    {
        await CheckAsync();
        _api.Modify<V1NetworkPolicy>(_cell.KubernetesNamespace, Ingress, policy => Change(policy, "ingress-rule"));
        var gate = _api.Gate(request =>
            request.Method == "PUT" && request.Path.EndsWith(Ingress, StringComparison.Ordinal));
        var slow = CheckAsync();
        await gate.Reached;

        Assert.IsType<Unit>(await CheckAsync());
        gate.Release();

        Assert.IsType<Unit>(await slow);
        Assert.True(Stored(Ingress).Matches(Desired(Ingress)));
    }

    [Fact]
    public async Task Policy_that_became_foreign_during_a_check_is_not_replaced()
    {
        await CheckAsync();
        _api.Modify<V1NetworkPolicy>(_cell.KubernetesNamespace, Ingress, policy => Change(policy, "ingress-rule"));
        var gate = _api.Gate(request =>
            request.Method == "PUT" && request.Path.EndsWith(Ingress, StringComparison.Ordinal));
        var check = CheckAsync();
        await gate.Reached;
        _api.Modify<V1NetworkPolicy>(
            _cell.KubernetesNamespace,
            Ingress,
            policy => policy.Metadata.Labels[PoleMetadataKeys.RuntimeCellId] = "another-cell");
        gate.Release();

        Assert.IsType<RuntimeCellNetworkPolicyOwnershipConflict>(await check);
        Assert.Equal("another-cell", Policy(Ingress).Metadata.Labels[PoleMetadataKeys.RuntimeCellId]);
    }

    [Fact]
    public async Task Policy_deleted_during_a_check_is_created_again()
    {
        await CheckAsync();
        _api.Modify<V1NetworkPolicy>(_cell.KubernetesNamespace, Ingress, policy => Change(policy, "ingress-rule"));
        var gate = _api.Gate(request =>
            request.Method == "PUT" && request.Path.EndsWith(Ingress, StringComparison.Ordinal));
        var check = CheckAsync();
        await gate.Reached;
        _api.Delete<V1NetworkPolicy>(_cell.KubernetesNamespace, Ingress);
        gate.Release();

        Assert.IsType<Unit>(await check);
        Assert.True(Stored(Ingress).Matches(Desired(Ingress)));
    }

    [Fact]
    public async Task Policy_conflict_that_does_not_end_is_reported()
    {
        await CheckAsync();
        _api.Modify<V1NetworkPolicy>(_cell.KubernetesNamespace, Ingress, policy => Change(policy, "ingress-rule"));
        _api.Fail(request => request.Method == "PUT", HttpStatusCode.Conflict, times: int.MaxValue);

        Assert.IsType<RuntimeCellNetworkPolicyUnavailable>(await CheckAsync());
        Assert.Equal(3, _api.Requests.Count(request => request.Method == "PUT"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Namespace_changed_during_a_check_is_read_again(bool foreign)
    {
        await CheckAsync();
        _api.Modify<V1Namespace>(
            null,
            _cell.KubernetesNamespace,
            item => item.Metadata.Labels.Remove(RestrictedPodSecurity.EnforceLabel));
        var gate = _api.Gate(request => request.Method == "PATCH" && request.Path.EndsWith(
            $"/namespaces/{_cell.KubernetesNamespace}",
            StringComparison.Ordinal));
        var check = CheckAsync();
        await gate.Reached;
        _api.Modify<V1Namespace>(
            null,
            _cell.KubernetesNamespace,
            item => item.Metadata.Labels[foreign ? PoleMetadataKeys.RuntimeCellId : "example.com/changed"] = "changed");
        gate.Release();

        var outcome = await check;

        var labels = _api.Get<V1Namespace>(null, _cell.KubernetesNamespace)!.Metadata.Labels;
        if (foreign)
        {
            Assert.IsType<RuntimeCellNamespaceOwnershipConflict>(outcome);
            Assert.DoesNotContain(RestrictedPodSecurity.EnforceLabel, labels.Keys);
        }
        else
        {
            Assert.IsType<Unit>(outcome);
            Assert.Equal(RestrictedPodSecurity.EnforceLevel, labels[RestrictedPodSecurity.EnforceLabel]);
        }
    }

    private static void Change(V1NetworkPolicy policy, string difference)
    {
        var spec = policy.Spec;
        switch (difference)
        {
            case "ingress-rule":
                spec.Ingress = [new V1NetworkPolicyIngressRule()];
                break;
            case "pod-selector":
                spec.PodSelector.MatchLabels = new Dictionary<string, string> { ["app"] = "one" };
                break;
            case "policy-types":
                spec.PolicyTypes = ["Ingress", "Egress"];
                break;
            case "no-policy-types":
                spec.PolicyTypes = null;
                break;
            case "label":
                policy.Metadata.Labels["example.com/extra"] = "yes";
                break;
            case "annotation":
                policy.Metadata.Annotations = new Dictionary<string, string> { ["example.com/extra"] = "yes" };
                break;
            case "owner":
                policy.Metadata.OwnerReferences =
                    [new V1OwnerReference { ApiVersion = "v1", Kind = "ConfigMap", Name = "owner", Uid = "uid" }];
                break;
            case "egress-rule":
                spec.Egress.Add(new V1NetworkPolicyEgressRule());
                break;
            case "no-egress":
                spec.Egress = null;
                break;
            case "port":
                spec.Egress[0].Ports[0].Port = 443;
                break;
            case "port-range":
                spec.Egress[0].Ports[0].EndPort = 65535;
                break;
            case "peer":
                spec.Egress[0].To[0].PodSelector = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(difference), difference, null);
        }
    }

    private async Task<object?> CheckAsync()
    {
        using var client = _api.CreateClient();
        return (await new KubernetesRuntimeCellNamespaceManager(new FixedKubernetesClientProvider(client))
            .EnsureCreatedAsync(_cell)).Value;
    }

    private StoredNetworkPolicy Stored(string name) =>
        new(JsonNode.Parse(KubernetesJson.Serialize(Policy(name)))!.AsObject());

    private V1NetworkPolicy Policy(string name) => _api.Get<V1NetworkPolicy>(_cell.KubernetesNamespace, name)!;

    private V1NetworkPolicy Desired(string name) => RuntimeCellNetworkPolicyManifestBuilder.Build(_cell)
        .Single(policy => policy.Metadata.Name == name);
}
