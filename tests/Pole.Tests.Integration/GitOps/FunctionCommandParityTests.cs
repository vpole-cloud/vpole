// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class FunctionCommandParityTests(
    MongoReplicaSetFixture fixture
) : FunctionCommandTestBase(fixture)
{
    /// <summary>
    ///     A user creates an app in one step and Git in two, so Git also records its configuration. Everything else is
    ///     the same.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_ends_in_the_same_state(bool ingress)
    {
        await PrepareAsync();
        if (ingress)
            await UseIngressAsync();
        var before = await UsageAsync();
        await ApplyFilesAsync(Declaration(secret: false), "created");
        var declared = await UsageAsync();

        Saved(await SendAsync(Creation()));

        await AssertSameStateAsync(different: "Audit");
        Assert.Equal(
            [
                "pole/function-app.created computeProfile",
                "pole/function-app.updated image.tag, scaling.minInstances, scaling.maxInstances, " +
                "environmentVariables, handlers, tags",
            ],
            await RecordsAsync(Declared));
        Assert.Equal(
            ["pole/function-app.created image.tag, computeProfile, scaling.minInstances, scaling.maxInstances"],
            await RecordsAsync(Requested));
        Assert.True(declared[CpuQuota.QuotaKey.Value] > before[CpuQuota.QuotaKey.Value]);
        Assert.Equal(Growth(before, declared), Growth(declared, await UsageAsync()));
        // The public address of a function is the gateway's, so its placement has none.
        Assert.Null((await PlacementAsync(Requested)).ResolvedPlacement.Ingress);
    }

    /// <summary>The triggers and the schedule go on, because their handlers did not change.</summary>
    [Fact]
    public async Task A_change_ends_in_the_same_state()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        await PromoteAsync(Declared);
        await PromoteAsync();
        var triggers = await TriggersAsync(1);
        var before = await UsageAsync();

        await ApplyFilesAsync(Declaration("two", "changed", "large"), "changed");
        var declared = await UsageAsync();
        Saved(await SendAsync(Change("two", "changed", compute: "large", expected: await VersionAsync())));

        await AssertSameStateAsync();
        Assert.Equal(Growth(before, declared), Growth(declared, await UsageAsync()));
        Assert.Equal(triggers, await TriggersAsync(2));
        var app = await AppAsync();
        Assert.Equal(2, app.Revision);
        Assert.NotNull(app.ActiveRevisionId);
        Assert.NotNull(app.PendingRevisionId);
    }

    [Fact]
    public async Task Equal_values_end_in_the_same_state()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        await PromoteAsync(Declared);
        await PromoteAsync();
        var before = await CountsAsync();

        await ApplyFilesAsync(Declaration(), "same values");
        Saved(await SendAsync(Change(expected: await VersionAsync())));

        Assert.Equal(before, await CountsAsync());
        await AssertSameStateAsync();
    }

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the app. After that cleanup both apps must be in the same state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_ends_in_the_same_state(bool connected)
    {
        await PrepareAsync();
        var before = await UsageAsync();
        ManifestFile[] files = connected ? [.. Declaration(), DeclaredConnection()] : Declaration();
        await ApplyFilesAsync(files, "created");
        var app = await CreateAsync();
        await PromoteAsync(Declared);
        await PromoteAsync();
        if (connected)
            await ConnectAsync("manual");

        var run = await RemoveFromRepositoryAsync(Groups());
        if (connected)
        {
            await CleanUpConnectionsOfAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        var confirmation = await ConfirmationAsync(app);
        Assert.Equal(connected, confirmation is not null);
        Saved(await SendAsync(Deletion(confirmation, expected: await VersionAsync())));
        if (connected)
            await CleanUpConnectionsOfAsync(Requested);

        await AssertSameStateAsync();
        Assert.Equal(before, await UsageAsync());
        Assert.All(
            await FunctionApps.Find(FilterDefinition<FunctionApp>.Empty).ToListAsync(),
            item => Assert.Equal(FunctionAppDesiredState.Deleting, item.DesiredState));
        Assert.Equal(0, await Connections.CountDocumentsAsync(FilterDefinition<ResourceConnection>.Empty));
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(await PreparationAsync(Declared, RouteOf("other"))));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.Equal(
            new FunctionAppNameTaken(Declared),
            Refused(await SendAsync(await PreparationAsync(Declared, RouteOf(Requested)))));
        Assert.Equal(
            new FunctionAppNameTaken(Declared),
            Refused(await SendAsync(Creation(Declared, RouteOf(Requested)))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_taken_route_is_refused()
    {
        await PrepareAsync();
        var route = RouteOf("taken");
        Saved(await SendAsync(await PreparationAsync("other-app", route)));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.Equal(new FunctionRouteTaken(route), Refused(await SendAsync(await PreparationAsync(route: route))));
        Assert.Equal(new FunctionRouteTaken(route), Refused(await SendAsync(Creation(route: route))));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Declaration(route: route))).Status);

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        await PromoteAsync(Declared);
        await PromoteAsync();
        var usage = await UsageAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(CpuQuota.QuotaKey, usage[CpuQuota.QuotaKey.Value])]),
                    DateTime.UtcNow));
        var before = await CountsAsync();
        var larger = Declaration()
            .Select(file => file with
            {
                Content = file.Content.Replace("maxInstances: 2", "maxInstances: 4", StringComparison.Ordinal),
            })
            .ToArray();
        var change = Change();

        await AssertBlockedAsync(await Apply(larger, commit: "larger"), "QuotaUnavailable");
        Assert.IsType<QuotaExecutionError>(
            Refused(
                await SendAsync(
                    change with
                    {
                        Spec = change.Spec with { Scaling = change.Spec.Scaling with { MaxInstances = 4 } },
                    })));
        Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Creation("another-app"))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_disabled_compute_profile_is_refused_only_for_a_new_choice()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        await PromoteAsync(Declared);
        await PromoteAsync();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .UpdateManyAsync(
                FilterDefinition<ComputeProfile>.Empty,
                Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        var before = await CountsAsync();

        Assert.Equal(
            new FunctionReferenceUnavailable(FunctionReference.ComputeProfile, "large"),
            Refused(await SendAsync(Change("two", compute: "large"))));
        Assert.Equal(
            new FunctionReferenceUnavailable(FunctionReference.ComputeProfile, "small"),
            Refused(await SendAsync(Creation("another-app"))));
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply(Declaration("two", compute: "large"), commit: "large")).Status);
        Assert.Equal(before, await CountsAsync());

        await ApplyFilesAsync(Declaration("two"), "same-profile");
        Saved(await SendAsync(Change("two", compute: "small")));
        await AssertSameStateAsync();
    }

    private async Task<string[]> RecordsAsync(string name) =>
        (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, (await AppAsync(name)).Id)).Select(record =>
            $"{record.ActionId} {string.Join(", ", record.Changes.Select(change => change.Field))}")
        .ToArray();

    private async Task<string[]> TriggersAsync(int revisionNumber)
    {
        var app = await AppAsync();
        var revision = await FunctionRevisions
            .Find(item => item.FunctionAppId == app.Id && item.RevisionNumber == revisionNumber)
            .SingleAsync();
        return revision.Spec.Handlers.Select(handler => handler.Trigger.ToString()).ToArray();
    }

    private static Dictionary<string, long> Growth(Dictionary<string, long> from, Dictionary<string, long> to) =>
        to.ToDictionary(item => item.Key, item => item.Value - from.GetValueOrDefault(item.Key));

    private static ManifestFile DeclaredConnection() => new(
        "connection.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceConnection
          metadata: { name: declared }
          spec:
            source: { kind: FunctionApp, name: {{Declared}} }
            destination: { kind: RedisService, name: {{Cache}} }
            endpoint: redis
          """);

    /// <summary>Records what the reconciler does when the network policies of the app's connections are gone.</summary>
    private async Task CleanUpConnectionsOfAsync(string name)
    {
        var id = (await AppAsync(name)).Id;
        foreach (var connection in await Connections.Find(item => item.SourceResourceId == id).ToListAsync())
        foreach (var target in Assert.IsType<DeletingResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
    }
}
