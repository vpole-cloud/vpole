// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Audit.Domain;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>The newest configuration again as a new revision: what it repeats, why it helps, and when it is refused.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class FunctionRedeployTests(
    MongoReplicaSetFixture fixture
) : FunctionCommandTestBase(fixture)
{
    private const string RotatedToken = "rotated-token-value";

    private readonly FakeKubernetesClientProvider _clusters = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.RemoveAll<IKubernetesClientProvider>();
        services.AddSingleton<IKubernetesClientProvider>(_clusters);
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _clusters.Dispose();
    }

    [Fact]
    public async Task The_newest_configuration_runs_again_as_a_new_revision()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var before = await AppAsync();
        var usage = await UsageAsync();
        var placement = await PlacementAsync(Requested);

        var redeployed = Redeployed(await SendAsync(Redeploy(await ETagAsync())));

        var app = await AppAsync();
        var revisions = await RevisionsAsync();
        Assert.Equal(
            (app.Id, app.PendingRevisionId, 2),
            (redeployed.FunctionAppId, redeployed.RevisionId, redeployed.RevisionNumber));
        Assert.Equal((before.Revision + 1, before.ActiveRevisionId), (app.Revision, app.ActiveRevisionId));
        Assert.Equal(before.Tags, app.Tags);
        Assert.Equal(2, revisions.Count);
        Assert.Equal(revisions[0].Spec.ToBsonDocument(), revisions[1].Spec.ToBsonDocument());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(
            placement.ResolvedPlacement.ToBsonDocument(),
            (await PlacementAsync(Requested)).ResolvedPlacement.ToBsonDocument());
        var record = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, app.Id))[^1];
        Assert.Equal("pole/function-app.redeployed", record.ActionId);
        Assert.Empty(record.Changes);

        // It is an ordinary revision: it becomes active, and the next one can follow.
        await PromoteAsync();
        Redeployed(await SendAsync(Redeploy()));
    }

    /// <summary>The pods read the Secret by reference, so only new pods get the new value.</summary>
    [Fact]
    public async Task A_new_revision_starts_with_the_rotated_value_and_the_current_telemetry_receiver()
    {
        await PrepareAsync();
        await CreateAsync();
        var placement = await PlacementAsync(Requested);
        var api = _clusters.Add(
            placement.ResolvedPlacement.DeploymentTargetId,
            new FakeKubernetesApi().AddNamespace(placement.ResolvedPlacement.KubernetesNamespace));
        var first = await StartAsync(api, receiver: null);
        Assert.Equal(SecretLeakProbe.Marker, TokenOf(api, first));
        Assert.DoesNotContain(Environment(first), item => item.Name == "OTEL_EXPORTER_OTLP_ENDPOINT");
        await PromoteAsync();
        Services.ActAs(Data.User);
        var secret = await Fixture.Database
            .GetCollection<Secret>("Secrets")
            .Find(item => item.Name == Token)
            .SingleAsync();
        Assert.IsType<Secret>(
            await new SecretUserCommands(Services, Data.User).SupplyAsync(
                secret.TenantId,
                secret.Id,
                secret.CurrentVersion,
                new Dictionary<string, string> { ["token"] = RotatedToken }));

        Redeployed(await SendAsync(Redeploy()));
        var second = await StartAsync(api, receiver: "monitoring");

        Assert.NotEqual(first.Metadata.Name, second.Metadata.Name);
        Assert.Equal(RotatedToken, TokenOf(api, second));
        Assert.Equal(
            "http://vpole-telemetry-receiver.monitoring.svc:4318",
            Environment(second).Single(item => item.Name == "OTEL_EXPORTER_OTLP_ENDPOINT").Value);
        Assert.DoesNotContain(
            Environment(api.Get<V1Deployment>(first.Metadata.NamespaceProperty, first.Metadata.Name)!),
            item => item.Name == "OTEL_EXPORTER_OTLP_ENDPOINT");
    }

    /// <summary>The app runs an older revision after a failure, but the user asked for the newest settings.</summary>
    [Fact]
    public async Task A_failed_revision_is_tried_again()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        Saved(await SendAsync(Change("two")));
        await FailFunctionRuntime(await AppAsync());

        Redeployed(await SendAsync(Redeploy()));

        var revisions = await RevisionsAsync();
        Assert.Equal(["one", "two", "two"], revisions.Select(item => item.Spec.Image.Tag));
        Assert.Equal((await AppAsync()).PendingRevisionId, revisions[^1].Id);
    }

    [Fact]
    public async Task Nothing_is_redeployed_during_another_change_or_from_an_outdated_page()
    {
        await PrepareAsync();
        Saved(await SendAsync(await PreparationAsync()));
        Assert.IsType<FunctionAppConfigurationUnavailable>(Refused(await SendAsync(Redeploy())));
        await SendAsync(Binding());
        Saved(await SendAsync(Change()));
        var outdated = await ETagAsync();
        Assert.IsType<FunctionAppHasPendingRevision>(Refused(await SendAsync(Redeploy())));
        await PromoteAsync();
        Saved(await SendAsync(Change("two")));
        await PromoteAsync();
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.IsType<FunctionAppVersionChanged>(Refused(await SendAsync(Redeploy(outdated))));
        AfterPlacementRead = ChangeAndPromoteAsync;
        Assert.IsType<FunctionAppVersionChanged>(Refused(await SendAsync(Redeploy(await ETagAsync()))));
        AfterPlacementRead = ChangeAndPromoteAsync;
        Assert.IsType<FunctionAppRevisionChanged>(Refused(await SendAsync(Redeploy())));

        Assert.Equal(4, (await RevisionsAsync()).Count);
        Assert.NotEqual(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Redeployed(await SendAsync(Redeploy(await ETagAsync())));
        await PromoteAsync();
        Saved(await SendAsync(Deletion()));
        Assert.IsType<FunctionAppIsDeleting>(Refused(await SendAsync(Redeploy())));
        Assert.Equal(5, (await RevisionsAsync()).Count);

        async Task ChangeAndPromoteAsync()
        {
            AfterPlacementRead = null;
            Saved(await SendAsync(Change("two", mode: Guid.NewGuid().ToString("N"))));
            await PromoteAsync();
        }
    }

    /// <summary>The reconciler moves the revision of a placement by itself, and that must not refuse a user.</summary>
    [Fact]
    public async Task Progress_of_the_platform_after_the_first_read_refuses_nobody()
    {
        await PrepareAsync();
        var app = await CreateAsync();
        await PromoteAsync();
        var reads = 0;
        AfterPlacementRead = async () =>
        {
            if (reads++ == 0)
                await DbContext.ResourceDeployments.UpdateOneAsync(
                    item => item.ResourceId == app.Id,
                    Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        };

        Redeployed(await SendAsync(Redeploy(await ETagAsync())));

        Assert.Equal(2, reads);
        Assert.Equal(2, (await RevisionsAsync()).Count);
    }

    /// <summary>Everything is written when the placement refuses, so a new revision must not stay behind.</summary>
    [Fact]
    public async Task A_refusal_at_the_end_leaves_nothing_behind()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var before = await CountsAsync();
        RefuseAfterWrites = true;

        Assert.IsType<ResourceDeploymentPlacementUnavailable>(
            Assert.IsType<ResourceDeploymentMutationError>(Refused(await SendAsync(Redeploy()))).Value);

        Assert.Equal(before, await CountsAsync());
        Assert.Single(await RevisionsAsync());
        RefuseAfterWrites = false;
        Redeployed(await SendAsync(Redeploy()));
    }

    /// <summary>The repeated configuration is the declared one, so the repository has nothing to repair.</summary>
    [Fact]
    public async Task A_user_redeploys_an_app_from_Git_and_Git_finds_no_difference()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        Assert.IsType<FunctionAppHasPendingRevision>(Refused(await SendAsync(Redeploy(name: Declared))));
        await PromoteAsync(Declared);

        Redeployed(await SendAsync(Redeploy(name: Declared)));

        var before = await CountsAsync();
        await ApplyFilesAsync(Declaration(), "during-the-rollout");
        Assert.Equal(before, await CountsAsync());
        await PromoteAsync(Declared);
        before = await CountsAsync();
        await ApplyFilesAsync(Declaration(), "after-the-rollout");
        Assert.Equal(before, await CountsAsync());
        var app = await AppAsync(Declared);
        Assert.Equal(2, app.Revision);
        Assert.IsType<UserAuditActorRecord>(
            Assert.Single(
                    await Fixture.Database.AuditRecordsForAsync(Data.TenantId, app.Id),
                    record => record.ActionId == "pole/function-app.redeployed")
                .Actor);

        // Everything else stays with the repository, also a change that names the values of the declaration.
        var usage = await UsageAsync();
        foreach (var refused in new[]
                 {
                     await SendAsync(Change(name: Declared)), await SendAsync(Change("two", name: Declared)),
                     await SendAsync(Deletion(name: Declared)),
                 })
            Assert.IsType<FunctionAppGitOwnedConfiguration>(Refused(refused));
        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        await ApplyFilesAsync(Declaration("two"), "changed");
        Assert.Equal(["one", "one", "two"], (await RevisionsAsync(Declared)).Select(item => item.Spec.Image.Tag));
    }

    [Fact]
    public async Task A_plan_that_waits_for_approval_is_made_again_after_a_redeploy()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await PromoteAsync(Declared);
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        var identity = new GitSourceIdentity(owner.TenantId, owner.Id);
        repository.Publish(owner.Repository.ExternalRepositoryId, Groups(), "removed");
        var waiting = await PreviewAsync();

        Redeployed(await SendAsync(Redeploy(name: Declared)));

        Assert.IsType<GitPreviewStale>(await ConfirmAsync(waiting));
        Assert.Equal(FunctionAppDesiredState.Enabled, (await AppAsync(Declared)).DesiredState);
        Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(await PreviewAsync()));
        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);
        Assert.Equal(FunctionAppDesiredState.Deleting, (await AppAsync(Declared)).DesiredState);

        async Task<GitOperationPreview> PreviewAsync() => Assert.IsType<GitOperationPreview>(
            (await Services.GetRequiredService<GitLifecyclePreviews>()
                .CreateAsync(
                    new CreateLifecyclePreview(
                        identity,
                        owner.Revision,
                        new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                    default)).Value);

        async Task<object?> ConfirmAsync(GitOperationPreview preview) => (await Services
            .GetRequiredService<GitLifecyclePreviews>()
            .ConfirmAsync(
                new ConfirmLifecyclePreview(identity, preview.Id, preview.Revision, Data.UserId),
                TestAuditActors.User,
                default)).Value;
    }

    private RedeployFunctionAppRequest Redeploy(string? ifMatch = null, string name = Requested) => new(
        name,
        Data.TenantId,
        ifMatch);

    private async Task<string> ETagAsync()
    {
        var version = await VersionAsync();
        return $"\"{version.Id}.{version.Revision}\"";
    }

    private async Task<List<FunctionRevision>> RevisionsAsync(string name = Requested)
    {
        var app = await AppAsync(name);
        return await FunctionRevisions.Find(item => item.FunctionAppId == app.Id)
            .SortBy(item => item.RevisionNumber)
            .ToListAsync();
    }

    /// <summary>What the runtime does with the waiting revision, over a cluster that keeps the objects.</summary>
    private async Task<V1Deployment> StartAsync(FakeKubernetesApi api, string? receiver)
    {
        var app = await AppAsync();
        var revision = await FunctionRevisions.Find(item => item.Id == app.PendingRevisionId).SingleAsync();
        await using var scope = Services.CreateAsyncScope();
        var placement = Assert.IsType<FunctionResourcePlacement>(
            (await new FunctionResourcePlacementResolver(
                    scope.ServiceProvider.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>())
                .ResolveForStopAsync(app)).Value);
        var subject = new FunctionRevisionInKubernetes(app, revision, placement);
        var manager = new FunctionRevisionKubernetesManager(
            _clusters,
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target(id, receiver)),
            (_, _) => Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
            [],
            Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new NetworkPolicyWaitOptions()));
        var applied = await manager.ApplyAsync(subject);
        Assert.True(applied is FunctionRevisionKubernetesMutationCompleted, applied.Value?.ToString());
        return api.Get<V1Deployment>(subject.Namespace, subject.DeploymentName)!;
    }

    private static DeploymentTargetLookupDto Target(string id, string? receiver) => new(
        id,
        "Target",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    FunctionResourceDeployment.GatewaySourceName,
                    new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
            receiver is null
                ? DeploymentTargetNetworkDestinationsDto.None
                : new DeploymentTargetNetworkDestinationsDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                        DeploymentTargetNetworkDestinationsDto.TelemetryCollectorName,
                        new DeploymentTargetPodNetworkDestinationDto(
                            receiver,
                            ImmutableDictionary<string, string>.Empty.Add("app", "collector"),
                            [4318])))),
        1,
        true,
        true,
        false,
        "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Unknown,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.EnforcementNotEstablished,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));

    private static IList<V1EnvVar> Environment(V1Deployment deployment) =>
        Assert.Single(deployment.Spec.Template.Spec.Containers).Env;

    /// <summary>The value that a pod of the deployment reads when it starts.</summary>
    private static string TokenOf(FakeKubernetesApi api, V1Deployment deployment)
    {
        var reference = Environment(deployment).Single(item => item.Name == "TOKEN").ValueFrom.SecretKeyRef;
        return Encoding.UTF8.GetString(
            api.Get<V1Secret>(deployment.Metadata.NamespaceProperty, reference.Name)!.Data[reference.Key]);
    }

    private static RedeployFunctionAppResponse Redeployed(MediatorResult<RedeployFunctionAppOutcome> result)
    {
        var outcome = Assert.IsType<RedeployFunctionAppOutcome>(result.Value);
        if (outcome.Value is FunctionCommandError error)
            Assert.Fail($"The redeploy was refused: {error.Value}");
        return Assert.IsType<RedeployFunctionAppResponse>(outcome.Value);
    }

    private static object Refused(MediatorResult<RedeployFunctionAppOutcome> result) => Assert
        .IsType<FunctionCommandError>(Assert.IsType<RedeployFunctionAppOutcome>(result.Value).Value)
        .Value!;
}
