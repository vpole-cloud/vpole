// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Consumers;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     The managed credential of a resource can have a second consumer. It must protect the owner of the credential and
///     its group from removal, and must not block the plans that keep them.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class SharedCredentialLifecycleTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private static readonly ManifestFile Spare = new(
        "spare.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: {name: spare}
        spec: {}
        """);

    private GitLifecyclePreviews Previews => Services.GetRequiredService<GitLifecyclePreviews>();

    private ManifestFile[] Group => Only("ResourceGroup", "IsolationScope");

    [Fact]
    public async Task An_unrelated_group_can_be_removed_while_a_managed_credential_is_shared()
    {
        var cluster = await DeclareAsync();
        var binding = await ShareAsync();

        var detached = Assert.IsType<GitOperationPreview>(
            await PreviewAsync([.. PostgresSnapshot(), Service(), Spare], new GitPreviewDetachSource()));
        Assert.All(detached.Operations, item => Assert.Equal(GitLifecycleAction.Detach, item.Action));
        var run = await ConfirmRemovalAsync([.. PostgresSnapshot(), Service()], "without-spare");

        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.False(await Inventory.Find(item => item.SourceId == source && item.Name == "spare").AnyAsync());
        await AssertKeptAsync(cluster, binding);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plans_that_remove_or_replace_the_owner_or_its_group_name_the_other_binding(bool groupInSource)
    {
        var cluster = await DeclareAsync();
        var binding = await ShareAsync();
        if (!groupInSource)
            await ReleaseGroupAsync();
        ManifestFile[] kept = groupInSource ? [.. Group, Service(), Spare] : [Spare];
        ManifestFile[] all = groupInSource ? [.. PostgresSnapshot(), Service(), Spare] : [.. Cluster(), Spare];

        await AssertNamesBindingAsync(await PreviewAsync(kept));
        await AssertNamesBindingAsync(await PreviewAsync([Spare]));
        await AssertNamesBindingAsync(await PreviewAsync(all, Replace("PostgresCluster", cluster.Name, cluster.Id)));
        if (groupInSource)
            await AssertNamesBindingAsync(
                await PreviewAsync(all, Replace("ResourceGroup", "postgres-group", cluster.ResourceGroupId)));
        else
            Assert.IsType<GitOperationPreview>(await PreviewAsync(Cluster()));
        await AssertKeptAsync(cluster, binding);

        async Task AssertNamesBindingAsync(object? outcome)
        {
            var credential = await CredentialAsync();
            var retained = Assert.IsType<GitLifecycleDependencyRetained>(
                Assert.IsType<GitPreviewRejected>(outcome).Failure);
            var blocker = Assert.Single(retained.Blockers!.Items, item => item.Required.ResourceId == cluster.Id);
            Assert.Equal(binding, blocker.Dependent.ResourceId);
            Assert.Equal(new ResourceAddress("SecretBinding", credential.Name), blocker.Dependent.Address);
            Assert.Equal(GitLifecycleBlockerManager.Manual, blocker.ManagedBy);
            Assert.Equal(new GitLifecycleManagingResource(SecretResourceType.Id, credential.Id), blocker.ManagedOn);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_binding_that_appears_after_the_preview_stops_the_removal(bool groupInSource, bool confirmed)
    {
        var cluster = await DeclareAsync();
        if (!groupInSource)
            await ReleaseGroupAsync();
        var preview = Assert.IsType<GitOperationPreview>(
            await PreviewAsync(groupInSource ? [.. Group, Service(), Spare] : [Spare]));
        Assert.Contains("PostgresCluster/database", Removed(preview));

        string binding;
        if (confirmed)
        {
            var scheduled = Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(preview));
            binding = await ShareAsync();
            await ProcessAsync();
            var run = await RunAsync(scheduled.RunId);
            Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
            Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        }
        else
        {
            binding = await ShareAsync();
            Assert.IsType<GitPreviewStale>(await ConfirmAsync(preview));
        }

        await AssertKeptAsync(cluster, binding);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_binding_that_appears_after_the_removal_started_keeps_the_credential_and_its_group(
        bool removeGroup)
    {
        var cluster = await DeclareAsync(withService: !removeGroup);
        var credential = await CredentialAsync();

        var waiting = await ConfirmRemovalAsync(removeGroup ? [Spare] : [.. Group, Service(), Spare], "without");
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);
        var binding = removeGroup ? await InsertBindingAsync() : await ShareAsync();
        await FinalizeAsync(cluster);
        await ResumeConnectionLifecycleAsync(await RunAsync(waiting.Id));

        Assert.False(await PostgresResources.Find(item => item.Id == cluster.Id).AnyAsync());
        var kept = await Secrets.Find(item => item.Id == credential.Id).SingleAsync();
        Assert.IsType<UnmanagedSecret>(kept.Management);
        Assert.Equal(binding, Assert.Single(kept.Bindings).Id);
        Assert.Equal(credential.CurrentVersion, kept.CurrentVersion);
        Assert.True(await DbContext.ResourceRegistrations.Find(item => item.ResourceId == credential.Id).AnyAsync());
        Assert.IsType<ActiveResourceGroupLifecycleState>(
            (await DbContext.ResourceGroups.Find(item => item.Id == cluster.ResourceGroupId).SingleAsync()).Lifecycle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_owner_and_its_group_can_be_removed_after_the_other_binding_is_gone(bool consumerDeleted)
    {
        var cluster = await DeclareAsync();
        var binding = await ShareAsync();
        var credential = await CredentialAsync();
        Assert.IsType<GitPreviewRejected>(await PreviewAsync([Spare]));

        if (consumerDeleted)
        {
            var consumer = credential.Bindings.Single(item => item.Id == binding).Consumer;
            await Inventory.DeleteManyAsync(item => item.SourceId == source && item.Kind == "WebService");
            await DbContext.ResourceRegistrations.DeleteOneAsync(item => item.ResourceId == consumer.ResourceId);
            await WebServices.DeleteOneAsync(item => item.Id == consumer.ResourceId);
            await DbContext.ResourceDeployments.DeleteManyAsync(item => item.ResourceId == consumer.ResourceId);
            await new RemoveSecretBindingsOnResourceUnregistered(
                Services.GetRequiredService<RemoveConsumerSecretBindings>()).Handle(
                new ResourceUnregisteredEvent(credential.ResourceGroupId, consumer.ResourceType, consumer.ResourceId)
                    { EventCore = EventCore.Create(Data.TenantId) });
        }
        else
        {
            Assert.IsType<Secret>(
                (await Services.GetRequiredService<RemoveSecretBinding>()(
                    Data.TenantId,
                    credential.Id,
                    binding,
                    Data.Actor,
                    default)).Value);
        }

        var withoutCluster = Assert.IsType<GitOperationPreview>(
            await PreviewAsync(consumerDeleted ? [.. Group, Spare] : [.. Group, Service(), Spare]));
        Assert.Contains("PostgresCluster/database", Removed(withoutCluster));
        var withoutGroup = Assert.IsType<GitOperationPreview>(await PreviewAsync([Spare]));
        Assert.Contains("ResourceGroup/postgres-group", Removed(withoutGroup));

        var run = await ConfirmRemovalAsync([Spare], "without-group");
        Assert.IsType<GitRunWaitingCleanup>(run.State);
        if (consumerDeleted)
            Assert.IsNotType<ActivePostgresClusterLifecycle>(
                (await PostgresResources.Find(item => item.Id == cluster.Id).SingleAsync()).Lifecycle);
    }

    [Fact]
    public async Task A_binding_from_the_same_source_leaves_together_with_the_cluster_but_not_with_the_group()
    {
        var cluster = await DeclareAsync();
        var credential = await CredentialAsync();
        ManifestFile[] all = [.. PostgresSnapshot(), Service(), Spare, Binding(credential.Name)];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(all, commit: "shared")).Status);

        var group = Assert.IsType<GitPreviewRejected>(await PreviewAsync([Spare]));
        Assert.IsType<GitLifecycleDependencyRetained>(group.Failure);
        Assert.Equal(cluster.ResourceGroupId, group.Resource!.ResourceId);
        var run = await ConfirmRemovalAsync([.. Group, Service(), Spare], "without-cluster");

        Assert.IsType<GitRunWaitingCleanup>(run.State);
        Assert.Single((await CredentialAsync()).Bindings);
        await FinalizeAsync(cluster);
        Assert.False(await Secrets.Find(item => item.Id == credential.Id).AnyAsync());
    }

    [Fact]
    public async Task An_automatic_removal_ends_as_blocked_and_removes_nothing()
    {
        var cluster = await DeclareAsync();
        var binding = await ShareAsync();
        await Fixture.Database
            .GetCollection<RepositorySource>("GitRepositorySources")
            .UpdateOneAsync(
                item => item.Id == source,
                Builders<RepositorySource>.Update.Set(item => item.Prune, GitPrunePolicy.Prune));
        var inventory = await Inventory.CountDocumentsAsync(item => item.SourceId == source);
        var registrations = await DbContext.ResourceRegistrations.CountDocumentsAsync(item =>
            item.ResourceGroupId == cluster.ResourceGroupId);

        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply([Spare], commit: "without-group")).Status);

        var run = await Pipeline.LatestAsync(source);
        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal(nameof(GitLifecycleDependencyRetained), diagnostic.Code);
        Assert.Contains(diagnostic.Block!.Blockers, item => item.Dependent.ResourceId == binding);
        Assert.Equal(inventory, await Inventory.CountDocumentsAsync(item => item.SourceId == source));
        Assert.Equal(
            registrations,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(item =>
                item.ResourceGroupId == cluster.ResourceGroupId));
        await AssertKeptAsync(cluster, binding);
    }

    [Fact]
    public async Task The_group_refuses_its_removal_without_a_plan()
    {
        var cluster = await DeclareAsync();
        var binding = await ShareAsync();
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>()
            .Single(item => item.Kind == "ResourceGroup");
        var reference = new GitLifecycleResourceReference(
            new ResourceAddress("ResourceGroup", "postgres-group"),
            cluster.ResourceGroupId);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var current = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, reference),
                session,
                default)).Value);
        Assert.Equal([(await CredentialAsync()).Id], current.RetainedBy);

        var removed = await provider.RemoveAsync(
            new RemoveLifecycleResourceRequest(
                new GitLifecycleAuthority(Data.TenantId, source, Id(), 1, 1, 1, "worker", 1, "preview", "action"),
                reference,
                current.Version),
            session,
            default);

        Assert.IsType<GitLifecycleDependencyRetained>(Assert.IsType<DeclarationReadBlocked>(removed.Value).Failure);
        await session.AbortTransactionAsync();
        await AssertKeptAsync(cluster, binding);
    }

    [Fact]
    public async Task A_shared_bucket_credential_protects_its_SeaweedFS_instance()
    {
        await SeedPostgresPlanningCatalog();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply([.. files, Spare])).Status);
        var instance = await LoadSeaweedFSAsync();
        ManifestFile[] withoutInstance = [AdoptionManifest("ResourceGroup", files), Spare];
        Assert.IsType<GitOperationPreview>(await PreviewAsync(withoutInstance));
        var credential = await SharedCredentialTestData.InsertAsync(
            Fixture.Database,
            await DbContext.ResourceGroups.Find(item => item.Id == instance.ResourceGroupId).SingleAsync(),
            "pole/seaweedfs",
            instance.Id);

        var rejected = Assert.IsType<GitPreviewRejected>(await PreviewAsync(withoutInstance));

        var blocker = Assert.Single(Assert.IsType<GitLifecycleDependencyRetained>(rejected.Failure).Blockers!.Items);
        Assert.Equal(credential.Bindings[1].Id, blocker.Dependent.ResourceId);
        Assert.Equal(instance.Id, blocker.Required.ResourceId);
        Assert.IsType<GitOperationPreview>(await PreviewAsync(files));
    }

    private static ManifestFile Service()
    {
        var node = Snapshot()[0]
            .Content
            .Split("\n---\n")
            .Select(item => JsonNode.Parse(item)!)
            .Single(item => item["kind"]!.GetValue<string>() == "WebService");
        node["spec"]!["resourceGroup"] = "postgres-group";
        node["spec"]!["placement"]!["isolationScope"] = "private-data";
        node["spec"]!.AsObject().Remove("secretEnvironment");
        return new ManifestFile("service.yaml", node.ToJsonString());
    }

    private static ManifestFile Binding(string secret) => new(
        "shared.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: SecretBinding
          metadata: {name: shared-access}
          spec:
            secret: {{secret}}
            consumer: {kind: WebService, name: demo-api}
          """);

    private static string[] Removed(GitOperationPreview preview) => preview.Operations
        .Where(item => item.Action == GitLifecycleAction.Remove)
        .Select(item => $"{item.Resource.Kind}/{item.Resource.Name}")
        .ToArray();

    private static GitPreviewReplacement Replace(
        string kind,
        string name,
        string id) => new([new GitReplacementSelection(new GitResourceIdentity(kind, name, id), kind, name)]);

    private ManifestFile[] Cluster() => Only("PostgresCluster", "SecretBinding", "Secret");

    private ManifestFile[] Only(params string[] kinds) => kinds
        .Select(kind => AdoptionManifest(kind, PostgresSnapshot()) with { Path = $"{kind}.yaml" })
        .ToArray();

    /// <summary>Declares the cluster with its group, a web service in the same group and an unrelated group.</summary>
    private async Task<PostgresCluster> DeclareAsync(bool withService = true)
    {
        await SeedPostgresPlanningCatalog();
        var cluster = await InitializePostgres([.. PostgresSnapshot(), Spare]);
        if (withService)
            Assert.Equal(
                RepositoryPipelineStatus.ConfigurationApplied,
                (await Apply([.. PostgresSnapshot(), Service(), Spare])).Status);
        return await PostgresResources.Find(item => item.Id == cluster.Id).SingleAsync();
    }

    /// <summary>The group, its scope and the web service stay, but this source does not manage them any more.</summary>
    private Task ReleaseGroupAsync() => Inventory.DeleteManyAsync(item => item.SourceId == source &&
        (item.Kind == "ResourceGroup" && item.Name != "spare" || item.Kind == "IsolationScope" ||
            item.Kind == "WebService"));

    private Task<Secret> CredentialAsync() => Secrets
        .Find(item => item.TenantId == Data.TenantId && item.Management is ProviderManagedSecret)
        .SingleAsync();

    /// <summary>Binds the credential to the web service with the operation that the API uses.</summary>
    private async Task<string> ShareAsync()
    {
        var service = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var binding = SecretBinding.Create(Id(), "pole/web-service", service.Id, new AllSecretDeployments(), []);
        Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistSecretBinding>()(
                Data.TenantId,
                (await CredentialAsync()).Id,
                binding,
                Data.Actor,
                default)).Value);
        return binding.Id;
    }

    /// <summary>Adds a binding without the admission, which would also change the version of the group.</summary>
    private async Task<string> InsertBindingAsync()
    {
        var credential = await CredentialAsync();
        var binding = SecretBinding.Create(Id(), "pole/web-service", Id(), new AllSecretDeployments(), []);
        await Secrets.ReplaceOneAsync(item => item.Id == credential.Id, credential.Bind(binding, DateTime.UtcNow));
        return binding.Id;
    }

    private async Task FinalizeAsync(PostgresCluster cluster)
    {
        var deployment = await DbContext.ResourceDeployments.Find(item => item.ResourceId == cluster.Id).SingleAsync();
        var now = deployment.UpdatedAtUtc.AddSeconds(1);
        var claim = Id();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deployment.Id,
            deployment.Start(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    now,
                    now.AddMinutes(2))
                .Complete(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    [],
                    now.AddSeconds(1)));
        await Services.GetRequiredService<FinalizePostgresClusterDeletion>().Invoke(Data.TenantId, cluster.Id, default);
    }

    private async Task<object?> PreviewAsync(ManifestFile[] files, GitPreviewIntent? intent = null)
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, files, "lifecycle");
        return (await Previews.CreateAsync(
            new CreateLifecyclePreview(
                new GitSourceIdentity(owner.TenantId, owner.Id),
                owner.Revision,
                intent ?? new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
            default)).Value;
    }

    private async Task<object?> ConfirmAsync(GitOperationPreview preview) => (await Previews.ConfirmAsync(
        new ConfirmLifecyclePreview(preview.Source.Source, preview.Id, preview.Revision, Data.UserId),
        TestAuditActors.User,
        default)).Value;

    private Task ProcessAsync() => Services.GetRequiredService<RepositorySourceJob>()
        .ProcessAsync(new GitSourceIdentity(Data.TenantId, source), default);

    private async Task<GitReconciliationRun> RunAsync(string id) => (await Services
        .GetRequiredService<GitRepositorySources>()
        .RunAsync(Data.TenantId, source, id, default))!;

    private async Task AssertKeptAsync(PostgresCluster cluster, string binding)
    {
        var current = await PostgresResources.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.IsType<ActivePostgresClusterLifecycle>(current.Lifecycle);
        Assert.Equal((cluster.Spec, cluster.Revision), (current.Spec, current.Revision));
        var credential = await CredentialAsync();
        Assert.Equal(cluster.Id, Assert.IsType<ProviderManagedSecret>(credential.Management).ResourceId);
        Assert.Equal(2, credential.Bindings.Length);
        Assert.Contains(credential.Bindings, item => item.Id == binding);
        Assert.IsType<ActiveResourceGroupLifecycleState>(
            (await DbContext.ResourceGroups.Find(item => item.Id == cluster.ResourceGroupId).SingleAsync()).Lifecycle);
    }
}
