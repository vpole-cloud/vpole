// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.Secrets.Application.Declarations;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class LifecycleAdoptionPreviewTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task WebService_adoption_preview_rejects_immutable_group_change_before_confirmation()
    {
        var originalFiles = StageFiveWebSnapshot(_ => { });
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(originalFiles)).Status);
        var service = await Service();
        await RetainAsManualAsync();
        await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup() with { Name = "other" });
        var changedFiles = StageFiveWebSnapshot(spec => spec["resourceGroup"] = "other");
        var file = AdoptionManifest("WebService", changedFiles);
        var adopter = await AdoptionSourceAsync([file]);
        var before = await BusinessEvents();
        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    adopter.Revision,
                    new GitPreviewAdoption([new GitResourceIdentity("WebService", service.Name, service.Id)])),
                default);
        var rejected = Assert.IsType<GitPreviewRejected>(outcome.Value);
        Assert.IsType<DeclarationReplacementRequired>(rejected.Failure);
        Assert.Equal(service.ResourceGroupId, (await Service()).ResourceGroupId);
        Assert.Equal(service.Revision, (await Service()).Revision);
        Assert.Equal(before, await BusinessEvents());
        Assert.Equal(0, await Inventory.CountDocumentsAsync(item => item.SourceId == adopter.Id));
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<GitOperationPreview>>()
                .CountDocumentsAsync(item => item.Source.Source.SourceId == adopter.Id));
    }

    [Theory]
    [InlineData("type: Nope")]
    [InlineData("methods: [GET]")]
    public async Task Preview_reports_an_invalid_function_trigger_type_as_an_invalid_snapshot(string type)
    {
        var files = FunctionSnapshot();
        var content = files[1]
            .Content
            .Replace(
                "methods: [GET], exposure: Internal, type: http",
                $"exposure: Internal, {type}",
                StringComparison.Ordinal);
        Assert.NotEqual(files[1].Content, content);
        files[1] = files[1] with { Content = content };
        var adopter = await AdoptionSourceAsync(files);

        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    adopter.Revision,
                    new GitPreviewAdoption([new GitResourceIdentity("FunctionApp", "function-worker", Id())])),
                default);

        Assert.Equal("SnapshotInvalid", Assert.IsType<GitPreviewReadFailed>(outcome.Value).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unnamed_manual_binding_adoption_uses_fresh_own_reads_and_rejects_external_changes(bool external)
    {
        await Apply();
        await Supply();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply()).Status);
        await RetainAsManualAsync();
        var secret = await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var binding = Assert.Single(secret.Bindings);
        var unnamed = secret with
        {
            Bindings = [binding with { Name = binding.Id }],
            Revision = secret.Revision + 1,
        };
        await Secrets.ReplaceOneAsync(item => item.Id == secret.Id, unnamed);
        var versions = Services.GetRequiredService<IMongoCollection<SecretVersion>>();
        var encrypted = await versions.Find(item => item.SecretId == secret.Id).SingleAsync();
        var valueHash = Convert.ToHexStringLower(SHA256.HashData(encrypted.ToBson()));
        var document = JsonNode.Parse(AdoptionManifest("SecretBinding", Snapshot()).Content)!;
        document["metadata"]!["name"] = "adopted-binding";
        var adopter = await AdoptionSourceAsync([new ManifestFile("binding.yaml", document.ToJsonString())]);
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    adopter.Revision,
                    new GitPreviewAdoption([new GitResourceIdentity("SecretBinding", "adopted-binding", binding.Id)])),
                default)).Value);
        Assert.Equal(
            binding.Id,
            Assert.Single((await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Bindings).Name);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        if (external)
            await Secrets.UpdateOneAsync(
                item => item.Id == secret.Id,
                Builders<Secret>.Update.Inc(item => item.ReferenceFence, 1));
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(adopter.TenantId, adopter.Id), default);
        var run = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(adopter.TenantId, adopter.Id, scheduled.RunId, default))!;
        if (external)
        {
            Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
            Assert.Equal(nameof(GitLifecycleApprovalStale), Assert.Single(run.Diagnostics).Code);
            Assert.Equal(
                binding.Id,
                Assert.Single((await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Bindings)
                    .Name);
            Assert.Equal(0, await Inventory.CountDocumentsAsync(item => item.SourceId == adopter.Id));
            return;
        }

        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        var adopted = await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var named = Assert.Single(adopted.Bindings);
        Assert.Equal(binding.Id, named.Id);
        Assert.Equal("adopted-binding", named.Name);
        Assert.Equal(binding.Consumer, named.Consumer);
        Assert.Equal(secret.CurrentVersion, adopted.CurrentVersion);
        Assert.Equal(
            valueHash,
            Convert.ToHexStringLower(
                SHA256.HashData((await versions.Find(item => item.SecretId == secret.Id).SingleAsync()).ToBson())));
        var owned = await Inventory.Find(item => item.SourceId == adopter.Id).SingleAsync();
        Assert.Equal(binding.Id, owned.ResourceId);
        Assert.Equal("SecretBinding", owned.Kind);
    }

    [Fact]
    public async Task A_binding_with_a_name_is_not_adopted_under_another_one()
    {
        await Apply();
        await Supply();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply()).Status);
        await RetainAsManualAsync();
        var binding = Assert.Single(
            (await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Bindings);
        Assert.False(binding.HasGeneratedName);
        var document = JsonNode.Parse(AdoptionManifest("SecretBinding", Snapshot()).Content)!;
        document["metadata"]!["name"] = "another-name";
        var adopter = await AdoptionSourceAsync([new ManifestFile("binding.yaml", document.ToJsonString())]);

        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    adopter.Revision,
                    new GitPreviewAdoption([new GitResourceIdentity("SecretBinding", "another-name", binding.Id)])),
                default);

        Assert.Equal(new DeclarationIdentityChanged(), Assert.IsType<GitPreviewRejected>(outcome.Value).Failure);
        Assert.Equal(
            binding.Name,
            Assert.Single((await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Bindings).Name);
    }

    /// <summary>The name in the manifest belongs to a binding of another Secret, so the adopted one cannot get it.</summary>
    [Fact]
    public async Task A_binding_is_not_adopted_under_the_name_of_another_binding()
    {
        await Apply();
        await Supply();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply()).Status);
        await RetainAsManualAsync();
        var secret = await Secrets.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var binding = Assert.Single(secret.Bindings);
        await Secrets.ReplaceOneAsync(
            item => item.Id == secret.Id,
            secret with { Bindings = [binding with { Name = binding.Id }] });
        var other = SecretFactory.CreateMetadata(
                Id(),
                secret.TenantId,
                secret.ResourceGroupId,
                secret.IsolationScopeId,
                "other",
                "",
                ["API_TOKEN"],
                DateTime.UtcNow)
            .Bind(binding with { Id = Id(), Name = "adopted-binding" }, DateTime.UtcNow);
        await Secrets.InsertOneAsync(other);
        var document = JsonNode.Parse(AdoptionManifest("SecretBinding", Snapshot()).Content)!;
        document["metadata"]!["name"] = "adopted-binding";
        var adopter = await AdoptionSourceAsync([new ManifestFile("binding.yaml", document.ToJsonString())]);

        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    adopter.Revision,
                    new GitPreviewAdoption([new GitResourceIdentity("SecretBinding", "adopted-binding", binding.Id)])),
                default);

        Assert.Equal(
            new SecretBindingDeclarationRejected(SecretBindingDeclarationError.BindingNameTaken),
            Assert.IsType<GitPreviewRejected>(outcome.Value).Failure);
        Assert.Equal(
            binding.Id,
            Assert.Single((await Secrets.Find(item => item.Id == secret.Id).SingleAsync()).Bindings).Name);
    }
}
