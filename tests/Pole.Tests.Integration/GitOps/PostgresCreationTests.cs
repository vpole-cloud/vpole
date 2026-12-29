// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user creates a cluster in one step, with the password in the request. A declaration needs several, because a
///     Secret gives its password. Both end in the same state, and both are refused for the same reasons.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class PostgresCreationTests(
    MongoReplicaSetFixture fixture
) : PostgresCommandTestBase(fixture)
{
    /// <summary>A declared cluster starts with a second revision, once the Secret with its password is bound.</summary>
    private static readonly string[] ExpectedDifferences =
    [
        "Events.3",
        "Postgres.Revision",
        "Postgres.Provisioning._t",
        "Postgres.Provisioning.Bootstrap",
        "ResourceDeployments.ResourceRevision",
        "ResourceDeployments.Revision",
        "ResourceDeployments.DesiredGeneration",
        "ResourceDeployments.State.Generation",
        "binding",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_way_to_the_password_differs_from_a_declared_cluster(bool ingress)
    {
        if (ingress)
            await UseIngressAsync();
        await PrepareAsync();
        await ApplyAsync(Declaration());
        var usage = await UsageAsync();

        Saved(await SendAsync(Creation()));

        var differences = await DifferencesAsync();
        Assert.True(
            differences.Select(item => item[..item.IndexOf(':')]).SequenceEqual(ExpectedDifferences),
            string.Join("\n", differences));
        Assert.Equal(Twice(usage), await UsageAsync());
        Assert.IsType<DirectPostgresProvisioning>((await ClusterAsync(Requested)).Provisioning);
    }

    [Fact]
    public async Task A_name_that_breaks_the_rule_is_refused()
    {
        await PrepareAsync();
        var tooLong = new string('a', PostgresName.MaximumLength + 1);

        foreach (var name in new[] { tooLong, "Orders", "orders-" })
        {
            var rejected = Assert.IsType<PipelineRejected>((await SendAsync(Creation(name))).Value);
            Assert.Equal("Name", Assert.Single(Assert.IsType<RequestValidationRejected>(rejected.Reason).Errors).Key);
            var files = Declaration()
                .Select(file => file with
                {
                    Content = file.Content.Replace(Declared, name, StringComparison.Ordinal),
                })
                .ToArray();
            Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files, commit: name)).Status);
        }

        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        Assert.IsType<CreatePostgresClusterError.CreateNameAlreadyExists>(
            Assert.IsType<PostgresCommandError.Creation>(Refused(await SendAsync(Creation(Declared)))).Item);
        await AssertBlockedAsync(await Apply(Declaration()), "ExplicitAdoptionRequired");

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await PrepareAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(StorageQuota.QuotaKey, 3)]),
                    DateTime.UtcNow));

        Assert.IsType<PostgresCommandError.Quota>(Refused(await SendAsync(Creation())));
        await AssertBlockedAsync(await Apply(Declaration()), "QuotaUnavailable");

        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disabled_profile_is_refused(bool compute)
    {
        await PrepareAsync();
        if (compute)
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .UpdateOneAsync(
                    item => item.Id == TestData.DefaultComputeProfileId,
                    Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        else
            await DbContext.StorageProfiles.UpdateOneAsync(
                item => item.Id == NamedCatalogTestData.PostgresStorageProfileId,
                Builders<StorageProfile>.Update.Set(item => item.IsEnabled, false));

        Assert.Equal(
            compute
                ? PostgresCommandError.NewReferenceUnavailable(
                    PostgresReference.ComputeProfile,
                    NamedCatalogTestData.ProfileName)
                : PostgresCommandError.NewReferenceUnavailable(PostgresReference.StorageProfile, "postgres-storage"),
            Refused(await SendAsync(Creation())));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Declaration())).Status);

        await AssertNothingCreatedAsync();
    }

    /// <summary>A role in one group gives nothing in another one, and the scope is looked up in the group itself.</summary>
    [Fact]
    public async Task A_user_creates_only_in_a_group_where_they_may()
    {
        await PrepareAsync();
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        var hidden = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));

        Assert.IsType<TenantPermissionRequired>(await RejectedAsync(Creation(), Role(group.Id, TenantRole.Viewer)));
        var other = Role(group.Id, TenantRole.Member);
        Assert.Equal(
            (await RejectedAsync(Creation(group: "missing"), other)).ToString(),
            (await RejectedAsync(Creation(group: hidden.Name), other)).ToString()!.Replace(
                hidden.Name,
                "missing",
                StringComparison.Ordinal));
        Assert.Equal(
            PostgresCommandError.NewReferenceUnavailable(PostgresReference.IsolationScope, Scope),
            Refused(await SendAsync(Creation(group: hidden.Name), Role(hidden.Id, TenantRole.Member))));
        await AssertNothingCreatedAsync();

        Saved(await SendAsync(Creation(), other));
        Assert.Equal(group.Id, (await ClusterAsync(Requested)).ResourceGroupId);

        async Task<object> RejectedAsync(CreatePostgres command, ResourceGroupRoles roles) =>
            Assert.IsType<PipelineRejected>((await SendAsync(command, roles)).Value).Reason;

        static ResourceGroupRoles Role(string id, TenantRole role) =>
            new([new KeyValuePair<string, TenantRole>(id, role)]);
    }

    [Fact]
    public async Task An_automation_actor_never_brings_a_password()
    {
        await PrepareAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Creation(), new Automation()));

        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task The_password_of_a_user_stays_out_of_results_logs_records_and_events()
    {
        await PrepareAsync();
        var command = Creation();
        List<object?> results =
        [
            command,
            (await SendAsync(command)).Value,
            // The password is encrypted before the name turns out to be taken.
            (await SendAsync(Creation())).Value,
            (await SendAsync(Creation(password: SecretLeakProbe.Marker + new string('x', 64 * 1024)))).Value,
        ];

        Assert.Equal(1, results.OfType<PostgresCommandOutcome.PostgresCommandSaved>().Count());
        Assert.Equal(1, results.OfType<PostgresCommandOutcome.PostgresCommandRefused>().Count());
        Assert.Equal(1, results.OfType<PipelineRejected>().Count());
        await Leaks.AssertNoneAsync(
            Fixture.Database,
            results,
            "log",
            "Postgres",
            "SecretVersions",
            "OutboxMessages",
            "TenantAuditRecords");
    }

    private async Task ApplyAsync(ManifestFile[] files) => Assert.Equal(
        RepositoryPipelineStatus.ConfigurationApplied,
        (await Apply(files, commit: "created")).Status);

    /// <summary>The places where the stored state of both clusters differs, with both values.</summary>
    private async Task<string[]> DifferencesAsync()
    {
        var declared = await StateAsync(Declared);
        var requested = await StateAsync(Requested);
        List<string> differences = [];
        foreach (var part in declared.Keys.Union(requested.Keys))
            Compare(part, Read(declared.GetValueOrDefault(part)), Read(requested.GetValueOrDefault(part)));
        return [.. differences];

        // The events and the audit records are lines of text, and the other parts are documents.
        static JsonNode? Read(string? state) => state is null ? null :
            state.StartsWith('{') ? JsonNode.Parse(state) : new JsonObject(
                state.Split('\n').Select((line, index) => KeyValuePair.Create($"{index}", (JsonNode?)line)));

        void Compare(
            string path,
            JsonNode? left,
            JsonNode? right)
        {
            if (left is JsonObject first && right is JsonObject second)
                foreach (var name in first.Select(item => item.Key).Union(second.Select(item => item.Key)))
                    Compare($"{path}.{name}", first[name], second[name]);
            else if (!JsonNode.DeepEquals(left, right))
                differences.Add($"{path}: {left?.ToJsonString()} / {right?.ToJsonString()}");
        }
    }
}
