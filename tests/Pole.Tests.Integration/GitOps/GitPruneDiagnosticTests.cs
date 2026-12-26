// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public sealed partial class GitPrunePlanningTests
{
    [Fact]
    public async Task Manual_dependency_rejection_keeps_its_typed_diagnostic_in_persisted_and_API_run_results()
    {
        var source = await Create();
        await Own(source, widgets, "old", "old-id");
        await Insert(widgets, source.TenantId, "manual", "manual-id");
        await widgets.Documents.UpdateOneAsync(
            item => item["_id"] == "manual-id",
            Builders<BsonDocument>.Update.Set("TargetResourceId", "old-id"));
        repository.Files = [];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        var run = await Latest(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        var stored = Assert.Single(run.Diagnostics);
        Assert.Equal(nameof(GitLifecycleDependencyRetained), stored.Code);
        Assert.Equal(new GitResourceIdentity("Widget", "old", "old-id"), stored.Block!.Resource);
        Assert.Equal(1, stored.Block.BlockerTotal);
        Assert.Equal(
            new GitResourceIdentity("Widget", "manual", "manual-id"),
            Assert.Single(stored.Block.Blockers).Dependent);
        var view = (await Services.GetRequiredService<GitRepositoryQueries>()
            .RunAsync(source.TenantId, source.Id, run.Id, default))!;
        var shown = Assert.Single(view.Diagnostics);
        Assert.Equal(nameof(GitLifecycleDependencyRetained), shown.Code);
        // This read has no resolved caller, so it fails closed: the number, but no names.
        Assert.Null(Services.GetRequiredService<ITenantContextAccessor>().Current);
        Assert.Null(shown.Resource);
        Assert.Empty(shown.Blockers);
        Assert.Equal((0, 1), (shown.OmittedBlockerCount, shown.HiddenBlockerCount));
        Assert.Equal(2, await widgets.Documents.CountDocumentsAsync(_ => true));
        Assert.Equal(0, widgets.ApplyCalls);
    }

    [Fact]
    public async Task Unknown_owner_preview_failure_remains_generic_without_leaking_owner_payload()
    {
        var source = await Create();
        await Own(source, widgets, "old", "old-id");
        const string payload = "owner-private-diagnostic-payload";
        widgets.LifecycleFailure = new OwnerPreviewFailure(payload);
        repository.Files = [];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        var run = await Latest(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Equal("LifecyclePreviewBlocked", Assert.Single(run.Diagnostics).Code);
        var view = (await Services.GetRequiredService<GitRepositoryQueries>()
            .RunAsync(source.TenantId, source.Id, run.Id, default))!;
        Assert.Equal("LifecyclePreviewBlocked", Assert.Single(view.Diagnostics).Code);
        var json = JsonSerializer.Serialize(view);
        Assert.DoesNotContain(payload, json);
        Assert.DoesNotContain(nameof(OwnerPreviewFailure), json);
        Assert.Equal(1, await widgets.Documents.CountDocumentsAsync(_ => true));
        Assert.Equal(0, widgets.ApplyCalls);
    }

    [Fact]
    public async Task A_described_owner_failure_keeps_its_own_code_and_resource_without_its_payload()
    {
        var source = await Create();
        await Own(source, widgets, "old", "old-id");
        const string payload = "owner-private-diagnostic-payload";
        widgets.LifecycleFailure = new OwnerPreviewFailure(payload);
        widgets.Describe = failure => failure is OwnerPreviewFailure ? "WidgetUnavailable" : "Unexpected";
        repository.Files = [];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        var run = await Latest(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        var stored = Assert.Single(run.Diagnostics);
        Assert.Equal("WidgetUnavailable", stored.Code);
        Assert.Equal(new GitResourceIdentity("Widget", "old", "old-id"), stored.Block!.Resource);
        Assert.DoesNotContain(payload, run.ToBsonDocument().ToJson());
        var view = await Services.GetRequiredService<GitRepositoryQueries>()
            .RunAsync(source.TenantId, source.Id, run.Id, default);
        Assert.DoesNotContain(payload, JsonSerializer.Serialize(view));
    }

    public static TheoryData<IDeclarationFailure, string> RemovalRefusals =>
        new()
        {
            { new GitLifecycleDependencyRetained(), nameof(GitLifecycleDependencyRetained) },
            { new GitLifecycleOperationInProgress(), nameof(GitLifecycleOperationInProgress) },
        };

    [Theory]
    [MemberData(nameof(RemovalRefusals))]
    public async Task A_removal_that_its_owner_refuses_ends_the_run_and_names_the_resource(
        IDeclarationFailure refusal,
        string code)
    {
        var source = await Create();
        await Own(source, widgets, "old", "old-id");
        await Own(source, gadgets, "kept", "kept-id");
        widgets.RemovalFailure = refusal;
        repository.Files = [Manifest("Gadget", "kept")];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        var run = await Latest(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        var stored = Assert.Single(run.Diagnostics);
        Assert.Equal(code, stored.Code);
        Assert.Equal(new GitResourceIdentity("Widget", "old", "old-id"), stored.Block!.Resource);
        Assert.Empty(stored.Block.Blockers);
        Assert.Equal(1, await widgets.Documents.CountDocumentsAsync(_ => true));
    }

    private sealed record OwnerPreviewFailure(
        string Payload
    ) : IDeclarationFailure;
}
