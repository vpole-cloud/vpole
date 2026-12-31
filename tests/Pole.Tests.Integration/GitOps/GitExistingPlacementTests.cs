// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A plan for chosen resources does not adopt the others. A group or scope that somebody made by hand exists all the
///     same, also when its manifest is in the commit, so such a plan names it and never treats it as new.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitExistingPlacementTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private static readonly ManifestFile Spare = new(
        "spare.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: { name: spare }
        spec: {}
        """);

    private IMongoCollection<ManagedDeclaration> Inventory =>
        Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>();

    [Theory]
    [InlineData("RedisService", "IsolationScope")]
    [InlineData("RedisService", "ResourceGroup")]
    [InlineData("WebService", "IsolationScope")]
    [InlineData("WebService", "ResourceGroup")]
    public async Task An_adoption_names_the_place_that_has_to_be_adopted_too(string kind, string place)
    {
        var files = await ApplyAsync(kind);
        var resource = await ReleaseAsync(kind);
        var existing = await ReleaseAsync(place);

        var plan = await PlanAsync(new GitPreviewAdoption([resource]), files);

        AssertAdoptionRequired(plan, existing);
    }

    [Theory]
    [InlineData("RedisService", "IsolationScope")]
    [InlineData("RedisService", "ResourceGroup")]
    [InlineData("WebService", "IsolationScope")]
    [InlineData("WebService", "ResourceGroup")]
    public async Task A_removal_of_something_else_names_the_place_of_a_resource_that_stays(string kind, string place)
    {
        var files = await ApplyAsync(kind);
        var spare = await FindAsync("ResourceGroup", "spare");
        var existing = await ReleaseAsync(place);

        var plan = await PlanAsync(
            new GitPreviewRemoval([spare]),
            files.Where(file => file.Path != Spare.Path).ToArray());

        AssertAdoptionRequired(plan, existing);
    }

    /// <summary>The plan would remove the old one and then fail, because the name of the place is taken.</summary>
    [Theory]
    [InlineData("RedisService", "IsolationScope")]
    [InlineData("RedisService", "ResourceGroup")]
    [InlineData("WebService", "IsolationScope")]
    [InlineData("WebService", "ResourceGroup")]
    [InlineData("FunctionApp", "IsolationScope")]
    [InlineData("FunctionApp", "ResourceGroup")]
    public async Task A_replacement_does_not_remove_a_resource_whose_place_it_cannot_create(string kind, string place)
    {
        var files = await ApplyAsync(kind);
        var resource = await FindAsync(kind, null);
        var existing = await ReleaseAsync(place);

        var plan = await PlanAsync(
            new GitPreviewReplacement([new GitReplacementSelection(resource, resource.Kind, resource.Name)]),
            files);

        AssertAdoptionRequired(plan, existing);
    }

    private static void AssertAdoptionRequired(object? plan, GitResourceIdentity place)
    {
        Assert.True(plan is GitPreviewRejected { Failure: DeclarationAdoptionRequired }, Describe(plan));
        Assert.Equal(place, ((GitPreviewRejected)plan!).Resource);
    }

    private async Task<ManifestFile[]> ApplyAsync(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        ManifestFile[] files = [.. Declared(kind), Spare];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        return files;
    }

    /// <summary>The resource in an isolation scope of its own.</summary>
    private ManifestFile[] Declared(string kind) => kind switch
    {
        "RedisService" => RedisSnapshot(),
        "WebService" =>
        [
            .. StageFiveWebSnapshot(spec => spec["placement"]!["isolationScope"] = "private-place"),
            Place,
        ],
        "FunctionApp" => FunctionSnapshot(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static readonly ManifestFile Place = new(
        "place.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: IsolationScope
        metadata: { name: private-place }
        spec: { resourceGroup: demo }
        """);

    /// <summary>The resource stays, and no source manages it, as if somebody made it by hand.</summary>
    private async Task<GitResourceIdentity> ReleaseAsync(string kind)
    {
        var owned = await FindAsync(kind, null);
        await Inventory.DeleteOneAsync(item => item.TenantId == Data.TenantId && item.ResourceId == owned.ResourceId);
        return owned;
    }

    private async Task<GitResourceIdentity> FindAsync(string kind, string? name)
    {
        var found = await Inventory.Find(item =>
                item.TenantId == Data.TenantId && item.Kind == kind &&
                (name == null ? item.Name != "spare" : item.Name == name))
            .SingleAsync();
        return new GitResourceIdentity(found.Kind, found.Name, found.ResourceId);
    }
}
