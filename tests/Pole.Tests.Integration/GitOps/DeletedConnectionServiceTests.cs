// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A connection from Git whose service was deleted. A deleted service keeps its placement.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class DeletedConnectionServiceTests(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    private readonly CommandInterruption _interruption = new();

    private protected override ComparedResource Resource { get; } = new(
        "ResourceConnection",
        "ResourceConnections",
        "pole.resource-connections/",
        "pole/resource-connection.",
        IsWorkload: false);

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(_interruption);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(CommandInterruptionBehavior<,>));
    }

    /// <summary>The service is deleted after Git accepted its plan.</summary>
    [Theory]
    [InlineData(ResourceConnectionCommandTests.Source)]
    [InlineData(ResourceConnectionCommandTests.Destination)]
    public async Task Git_connects_no_service_that_was_deleted_after_its_plan(string deleted)
    {
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(ResourceConnectionCommandTests.ServiceManifests(), commit: "services")).Status);
        _interruption.AfterAuthorization = async request =>
        {
            if (request is not CreateResourceConnection)
                return;
            var service = await RedisResources.Find(item => item.Name == deleted).SingleAsync();
            await RedisResources.ReplaceOneAsync(
                item => item.Id == service.Id,
                service.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7)));
        };

        await AssertBlockedAsync(
            await Apply(ResourceConnectionCommandTests.Declaration()),
            nameof(ConnectionDeclarationUnavailable));

        Assert.Equal(0, await Connections.CountDocumentsAsync(FilterDefinition<ResourceConnection>.Empty));
    }
}
