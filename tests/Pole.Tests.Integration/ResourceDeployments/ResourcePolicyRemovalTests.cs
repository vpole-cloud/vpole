// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class ResourcePolicyRemovalTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string OtherDeploymentId = "507f1f77bcf86cd799439018";
    private const string Namespace = "pole-removal-test";
    private const string EgressPolicy = $"pole-egress-{DeploymentId}";

    private static readonly ResourcePolicyIdentity Identity = new(
        TenantId,
        ResourceTypeId.Create("pole/web-service"),
        "507f1f77bcf86cd799439012",
        DeploymentId,
        RuntimeCellId,
        TargetId,
        Namespace,
        DeploymentDesiredGeneration: 3,
        TargetWorkloadConfigurationRevision: 1);

    private static readonly ResourcePolicyIdentity OtherIdentity = Identity with
    {
        ResourceId = "507f1f77bcf86cd799439013",
        ResourceDeploymentId = OtherDeploymentId,
    };

    private static readonly RuntimeCell Cell = RuntimeCellFactory.Create(
        TenantId,
        "507f1f77bcf86cd799439021",
        "507f1f77bcf86cd799439022",
        TargetId,
        Namespace,
        new RuntimeCellFactory.CreateOptions(RuntimeCellId, DateTime.UnixEpoch));

    private readonly FakeKubernetesApi _api = new();
    private EnsureRuntimeCellIngressBaselineOutcome? _baseline;
    private int _baselineCalls;

    public ResourcePolicyRemovalTests() => _api.Seed(RuntimeCellNamespaceManifestBuilder.Build(Cell));

    /// <summary>The purposes of web services, Function Apps, PostgreSQL and of the egress policy of every type.</summary>
    [Fact]
    public async Task EveryPurpose_IsRemovedAlsoWithAnOlderGeneration()
    {
        foreach (var purpose in new[]
                 {
                     "egress", "web-public", "web-http01", "function-gateway", "postgres-replication",
                     "postgres-operator",
                 })
            Seed(Identity with { DeploymentDesiredGeneration = 1 }, purpose);

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        Assert.Equal(["pole-default-deny-egress", "pole-default-deny-ingress"], PolicyNames());
    }

    [Fact]
    public async Task BaselineIsRepairedBeforeTheFirstRemoval()
    {
        Seed(Identity, "egress");

        await RemoveAsync();

        var requests = _api.Requests.ToList();
        var removal = requests.FindIndex(request => request.Is("delete", "networkpolicies"));
        Assert.Equal(
            2,
            requests.Take(removal)
                .Count(request =>
                    request.Is("create", "networkpolicies") && request.ResponseStatus == HttpStatusCode.Created));
    }

    [Fact]
    public async Task OpenPolicy_IsClosedByItsOwnWriteBeforeItIsRemoved()
    {
        Seed(Identity, "web-public", open: true);

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        var writes = _api.Requests.Where(request => request.Name == $"pole-web-public-{DeploymentId}").ToList();
        Assert.Equal(["update", "delete"], writes.Select(request => request.Verb));
        Assert.Empty(writes[0].Json!["spec"]!["ingress"]?.AsArray() ?? []);
    }

    /// <summary>Both HTTP01 policies select every solver pod of the namespace.</summary>
    [Fact]
    public async Task PoliciesOfAnotherWebService_StayUntouched()
    {
        Seed(Identity, "web-http01", open: true);
        var others = new[] { "egress", "web-public", "web-http01" }
            .Select(purpose => Seed(OtherIdentity, purpose, open: true))
            .ToList();

        await RemoveAsync();

        foreach (var other in others)
        {
            var stored = _api.Get<V1NetworkPolicy>(Namespace, other.Metadata.Name)!;
            Assert.Equal(other.Metadata.ResourceVersion, stored.Metadata.ResourceVersion);
            Assert.False(ResourcePolicyMetadata.IsClosed(stored));
        }
    }

    [Theory]
    [InlineData(PoleMetadataKeys.TenantId)]
    [InlineData(PoleMetadataKeys.RuntimeCellId)]
    [InlineData(PoleMetadataKeys.DeploymentTargetId)]
    [InlineData(PoleMetadataKeys.ResourceId)]
    [InlineData(PoleMetadataKeys.ResourceDeploymentId)]
    [InlineData(ResourcePolicyMetadata.PolicyPurposeLabel)]
    public async Task PolicyWithOneOtherLabel_IsNotOwn(string label)
    {
        // A missing purpose is how policies of connections and Private Access look.
        var foreign = Seed(
            Identity,
            "egress",
            open: true,
            policy =>
            {
                if (label == ResourcePolicyMetadata.PolicyPurposeLabel)
                    policy.Metadata.Labels.Remove(label);
                else
                    policy.Metadata.Labels[label] = "another";
            });

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        var stored = _api.Get<V1NetworkPolicy>(Namespace, EgressPolicy)!;
        Assert.Equal(foreign.Metadata.ResourceVersion, stored.Metadata.ResourceVersion);
    }

    [Fact]
    public async Task PolicyWithAnotherName_IsNotOwn()
    {
        Seed(Identity, "egress", change: policy => policy.Metadata.Name = "someone-elses-policy");

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        Assert.Equal(["someone-elses-policy"], PolicyNames());
    }

    [Theory]
    [InlineData(ResourcePlacementState.Failed, true)]
    [InlineData(ResourcePlacementState.Deleting, true)]
    [InlineData(ResourcePlacementState.Deleted, true)]
    [InlineData(ResourcePlacementState.Provisioning, false)]
    [InlineData(ResourcePlacementState.Ready, false)]
    public Task CellThatIsNotReady_HoldsTheDeletionOnlyWhileItMayBecomeReady(
        ResourcePlacementState cellState,
        bool finishes) => AssertClosedPolicyStaysAsync(
        new RuntimeCellIngressBaselineNotReady(RuntimeCellId),
        cellState,
        finishes);

    [Fact]
    public async Task BaselineOwnedBySomeoneElse_DoesNotHoldTheDeletion()
    {
        await AssertClosedPolicyStaysAsync(
            new RuntimeCellIngressBaselineNamespaceOwnershipConflict(RuntimeCellId),
            ResourcePlacementState.Ready,
            finishes: true);
        await AssertClosedPolicyStaysAsync(
            new RuntimeCellIngressBaselinePolicyOwnershipConflict(RuntimeCellId),
            ResourcePlacementState.Ready,
            finishes: true);
    }

    [Fact]
    public async Task BaselineThatCannotBeConfirmedNow_HoldsTheDeletion()
    {
        EnsureRuntimeCellIngressBaselineOutcome[] outcomes =
        [
            new RuntimeCellIngressBaselineNamespaceUnavailable(RuntimeCellId),
            new RuntimeCellIngressBaselinePolicyUnavailable(RuntimeCellId),
            new RuntimeCellIngressBaselinePlacementMismatch(RuntimeCellId),
            new RuntimeCellIngressBaselineTargetNotFound(RuntimeCellId),
            new RuntimeCellIngressBaselineTargetDisabled(RuntimeCellId),
            new RuntimeCellIngressBaselineDefaultTargetNotConfigured(RuntimeCellId),
            new RuntimeCellIngressBaselineTargetConnectionUnavailable(RuntimeCellId),
        ];
        foreach (var outcome in outcomes)
            await AssertClosedPolicyStaysAsync(outcome, ResourcePlacementState.Ready, finishes: false);
    }

    [Fact]
    public async Task WithoutPolicies_NeedsNoBaseline()
    {
        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        Assert.Equal(0, _baselineCalls);
    }

    [Fact]
    public async Task MissingNamespace_IsCleanAndIsNotCreatedAgain()
    {
        _api.Delete<V1Namespace>(null, Namespace);
        _api.CompleteNamespaceDeletion(Namespace);

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        Assert.Null(_api.Get<V1Namespace>(null, Namespace));
        Assert.Equal(0, _baselineCalls);
    }

    [Fact]
    public async Task TerminatingNamespace_IsClean()
    {
        Seed(Identity, "egress");
        _api.Delete<V1Namespace>(null, Namespace);

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);

        Assert.Equal(0, _baselineCalls);
        Assert.DoesNotContain(_api.Requests, request => request.Verb == "delete");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolicyThatChangesBeforeItsRemoval_IsKeptForTheNextAttempt(bool replaced)
    {
        Seed(Identity, "egress");
        var gate = _api.Gate(request => request.Is("delete", "networkpolicies"));
        var removal = RemoveAsync();
        await gate.Reached;
        if (replaced)
        {
            _api.Delete<V1NetworkPolicy>(Namespace, EgressPolicy);
            Seed(Identity, "egress", open: true);
        }
        else
        {
            _api.Modify<V1NetworkPolicy>(Namespace, EgressPolicy, Open);
        }

        gate.Release();

        Assert.IsType<ResourcePoliciesRemovalPending>((await removal).Value);
        Assert.False(ResourcePolicyMetadata.IsClosed(_api.Get<V1NetworkPolicy>(Namespace, EgressPolicy)!));

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);
        Assert.Null(_api.Get<V1NetworkPolicy>(Namespace, EgressPolicy));
    }

    [Fact]
    public async Task PolicyThatChangesBeforeItIsClosed_IsNotRemoved()
    {
        Seed(Identity, "egress", open: true);
        var gate = _api.Gate(request => request.Is("update", "networkpolicies"));
        var removal = RemoveAsync();
        await gate.Reached;
        _api.Modify<V1NetworkPolicy>(
            Namespace,
            EgressPolicy,
            policy => policy.Metadata.Annotations["example.com/extra"] = "yes");
        gate.Release();

        Assert.IsType<ResourcePoliciesRemovalPending>((await removal).Value);

        Assert.DoesNotContain(_api.Requests, request => request.Verb == "delete");
    }

    [Fact]
    public async Task FinalizerOfAnotherController_HoldsTheDeletionUntilItIsGone()
    {
        Seed(Identity, "egress", change: policy => policy.Metadata.Finalizers = ["example.com/keep"]);

        Assert.IsType<ResourcePoliciesRemovalPending>((await RemoveAsync()).Value);

        _api.Modify<V1NetworkPolicy>(Namespace, EgressPolicy, policy => policy.Metadata.Finalizers = null);
        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);
    }

    [Fact]
    public async Task FailedRemoval_IsNotReportedAsDone()
    {
        Seed(Identity, "egress");
        _api.Fail(request => request.Is("delete", "networkpolicies"), HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<HttpOperationException>(RemoveAsync);

        Assert.NotNull(_api.Get<V1NetworkPolicy>(Namespace, EgressPolicy));
        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);
    }

    [Fact]
    public async Task TwoRemovalsAtOnce_BothFinish()
    {
        Seed(Identity, "egress");
        Seed(Identity, "web-public");
        var gate = _api.Gate(request => request.Is("delete", "networkpolicies"));
        var first = RemoveAsync();
        await gate.Reached;

        Assert.IsType<ResourcePoliciesRemoved>((await RemoveAsync()).Value);
        gate.Release();

        Assert.IsType<ResourcePoliciesRemoved>((await first).Value);
    }

    private async Task AssertClosedPolicyStaysAsync(
        EnsureRuntimeCellIngressBaselineOutcome baseline,
        ResourcePlacementState cellState,
        bool finishes)
    {
        _baseline = baseline;
        if (_api.Get<V1NetworkPolicy>(Namespace, EgressPolicy) is null)
            Seed(Identity, "egress");
        _api.Modify<V1NetworkPolicy>(Namespace, EgressPolicy, Open);

        var outcome = await RemoveAsync(cellState);

        if (finishes)
            Assert.Equal(
                baseline.Value!.GetType().Name,
                Assert.IsType<ResourcePoliciesLeftClosed>(outcome.Value).Reason);
        else
            Assert.IsType<ResourcePoliciesRemovalPending>(outcome.Value);
        Assert.True(ResourcePolicyMetadata.IsClosed(_api.Get<V1NetworkPolicy>(Namespace, EgressPolicy)!));
    }

    private IEnumerable<string> PolicyNames() =>
        _api.List<V1NetworkPolicy>(Namespace).Select(policy => policy.Metadata.Name);

    private V1NetworkPolicy Seed(
        ResourcePolicyIdentity identity,
        string purpose,
        bool open = false,
        Action<V1NetworkPolicy>? change = null)
    {
        var policy = new V1NetworkPolicy
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "NetworkPolicy",
            Metadata = ResourcePolicyMetadata.Create(identity, purpose),
            Spec = new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector(),
                PolicyTypes = [purpose == "egress" ? "Egress" : "Ingress"],
            },
        };
        if (open)
            Open(policy);
        change?.Invoke(policy);
        return _api.Seed(policy);
    }

    private static void Open(V1NetworkPolicy policy)
    {
        if (policy.Spec.PolicyTypes.Contains("Egress"))
            policy.Spec.Egress = [new V1NetworkPolicyEgressRule()];
        else
            policy.Spec.Ingress = [new V1NetworkPolicyIngressRule()];
    }

    private Task<RemoveResourcePoliciesOutcome> RemoveAsync() => RemoveAsync(ResourcePlacementState.Ready);

    private async Task<RemoveResourcePoliciesOutcome> RemoveAsync(ResourcePlacementState cellState)
    {
        using var kubernetes = _api.CreateClient();
        var provider = new FixedKubernetesClientProvider(kubernetes);
        var remover = new KubernetesResourcePolicyRemover(
            async (_, cancellationToken) =>
            {
                _baselineCalls++;
                if (_baseline is { } outcome)
                    return outcome;
                Assert.IsType<Unit>(
                    (await new KubernetesRuntimeCellNamespaceManager(provider).EnsureCreatedAsync(
                        Cell,
                        cancellationToken)).Value);
                return new RuntimeCellIngressBaselineReady();
            },
            provider);
        return await remover.InvokeAsync(Identity, cellState);
    }
}
