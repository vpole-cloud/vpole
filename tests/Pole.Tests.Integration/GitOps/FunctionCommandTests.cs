// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.FunctionApps;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the Functions commands refuse, and what happens when somebody else is faster.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class FunctionCommandTests(
    MongoReplicaSetFixture fixture
) : FunctionCommandTestBase(fixture)
{
    [Fact]
    public async Task Only_the_version_that_the_user_saw_is_changed_and_deleted()
    {
        await PrepareAsync();
        await CreateAsync();
        var first = await VersionAsync();
        await PromoteAsync();

        // A revision that became active is no change of the app.
        Assert.Equal(first, await VersionAsync());
        Saved(await SendAsync(Change("two", expected: first)));
        await PromoteAsync();
        var before = await CountsAsync();

        var changed = new FunctionAppVersionChanged(first.Id);
        Assert.Equal(changed, Refused(await SendAsync(Change("three", expected: first))));
        Assert.Equal(changed, Refused(await SendAsync(Deletion(expected: first))));

        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Deletion(expected: await VersionAsync())));
    }

    [Fact]
    public async Task Of_two_changes_of_one_version_only_one_is_accepted()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var version = await VersionAsync();

        var results = await Task.WhenAll(
            SendAsync(Change("two", expected: version)),
            SendAsync(Change("three", expected: version)));

        var refused = Assert.Single(
            results,
            result => Assert.IsType<FunctionCommandOutcome>(result.Value).Value is FunctionCommandError);
        Assert.True(Refused(refused) is FunctionAppVersionChanged or FunctionAppHasPendingRevision);
        Assert.Equal(version.Revision + 1, (await VersionAsync()).Revision);
        Assert.Equal(2, await RevisionCountAsync());
    }

    [Fact]
    public async Task A_change_waits_for_the_pending_revision_and_a_deletion_does_not()
    {
        await PrepareAsync();
        var app = await CreateAsync();
        var before = await CountsAsync();

        Assert.Equal(new FunctionAppHasPendingRevision(app.Id), Refused(await SendAsync(Change("two"))));

        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Deletion()));
        Assert.Equal(new FunctionAppIsDeleting(app.Id), Refused(await SendAsync(Change("two"))));
    }

    [Fact]
    public async Task Equal_values_create_no_revision_and_store_nothing()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await CreateAsync();
        await PromoteAsync();
        var command = Change();
        await AssertNothingChangesAsync();
        command = command with { ComputeProfile = "small" };
        await AssertNothingChangesAsync();
        command = command with { Spec = command.Spec with { Handlers = command.Spec.Handlers.Reverse() } };
        await AssertNothingChangesAsync();

        // Every value counts: each of these changes makes one revision, and the same request again makes none.
        Func<FunctionAppSpec, FunctionAppSpec>[] changes =
        [
            spec => spec with { Image = spec.Image with { Tag = "two" } },
            spec => spec with { Image = spec.Image with { Name = "another" } },
            spec => spec with { Image = spec.Image with { Server = "another.test" } },
            spec => spec with
            {
                Configuration = spec.Configuration with
                {
                    EnvironmentVariables = spec.Configuration.EnvironmentVariables.SetItem("APP_MODE", "test"),
                },
            },
            spec => spec with
            {
                Configuration = spec.Configuration with
                {
                    SecretReferences = spec.Configuration.SecretReferences.Clear()
                },
            },
            spec => spec with { Resources = spec.Resources with { Limits = new FunctionResourceValues(600, 512) } },
            spec => spec with { Scaling = spec.Scaling with { ScaleDownDelaySeconds = 90 } },
            spec => spec with { InternetAccess = !spec.InternetAccess },
            spec => WithTrigger<HttpFunctionTriggerRequest>(
                spec,
                trigger => trigger with { Methods = ["GET", "POST"] }),
            spec => WithTrigger<HttpFunctionTriggerRequest>(
                spec,
                trigger => trigger with { Exposure = FunctionExposure.Public }),
            spec => WithTrigger<TimerFunctionTriggerRequest>(spec, trigger => trigger with { Cron = "*/7 * * * *" }),
            spec => WithTrigger<TimerFunctionTriggerRequest>(
                spec,
                trigger => trigger with { Retry = new FunctionRetryPolicy(2, [6]) }),
            spec => spec with { Handlers = spec.Handlers.RemoveAt(0) },
        ];
        foreach (var change in changes)
        {
            command = command with { Spec = change(command.Spec) };
            await AssertOneRevisionAsync();
        }

        command = command with { Tags = ["functions", "another"] };
        await AssertOneRevisionAsync();
        command = command with { ComputeProfile = "large" };
        await AssertOneRevisionAsync();

        async Task AssertOneRevisionAsync()
        {
            var revisions = await RevisionCountAsync();
            Saved(await SendAsync(command));
            Assert.Equal(revisions + 1, await RevisionCountAsync());
            await PromoteAsync();
            await AssertNothingChangesAsync();
        }

        async Task AssertNothingChangesAsync()
        {
            var state = await StateAsync(Requested);
            var usage = await UsageAsync();
            var app = await AppAsync();

            var result = await SendAsync(command with { ExpectedVersions = [await VersionAsync()] });

            var saved = Assert.IsType<FunctionAppSaved>(Assert.IsType<FunctionCommandOutcome>(result.Value).Value);
            Assert.Equal((app.ActiveRevisionId, app.Revision), (saved.RevisionId, saved.RevisionNumber));
            Assert.Equal(app.Placement.ResourceDeploymentId, saved.Placement?.DeploymentId);
            Assert.Equal(state, await StateAsync(Requested));
            Assert.Equal(usage, await UsageAsync());
        }

        static FunctionAppSpec WithTrigger<TTrigger>(FunctionAppSpec spec, Func<TTrigger, TTrigger> change)
            where TTrigger : FunctionTriggerRequest => spec with
        {
            Handlers = spec.Handlers
                .Select(handler => handler.Trigger is TTrigger trigger
                    ? handler with { Trigger = change(trigger) }
                    : handler)
                .ToImmutableList(),
        };
    }

    /// <summary>The cause of a failure may be gone, so the values of a failed revision are worth another attempt.</summary>
    [Fact]
    public async Task Equal_values_are_a_new_attempt_after_a_failed_revision()
    {
        await PrepareAsync();
        await CreateAsync();
        await FailFunctionRuntime(await AppAsync());

        Saved(await SendAsync(Change()));
        Assert.Equal(2, await RevisionCountAsync());
        await PromoteAsync();
        Saved(await SendAsync(Change("two")));
        await FailFunctionRuntime(await AppAsync());

        Saved(await SendAsync(Change("two")));

        Assert.Equal(4, await RevisionCountAsync());
        Assert.NotNull((await AppAsync()).PendingRevisionId);
    }

    /// <summary>A placement that is still in progress, or is retried, needs no other attempt.</summary>
    [Theory]
    [InlineData("reconciling", 1)]
    [InlineData("failed-retryable", 1)]
    [InlineData("failed", 2)]
    public async Task Equal_values_are_a_new_attempt_only_after_the_placement_failed_for_good(
        string state,
        int expectedRevisions)
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var app = await AppAsync();
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == app.Placement.ResourceDeploymentId)
            .SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deployment.Id,
            state switch
            {
                "reconciling" => FunctionDeploymentStates.Claimed(deployment),
                "failed-retryable" => FunctionDeploymentStates.Failed(deployment, retryable: true),
                _ => FunctionDeploymentStates.Failed(deployment, retryable: false),
            });

        Saved(await SendAsync(Change()));

        Assert.Equal(expectedRevisions, await RevisionCountAsync());
        var after = await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync();
        Assert.Equal(expectedRevisions == 2, after.DesiredGeneration > deployment.DesiredGeneration);
    }

    [Fact]
    public async Task A_repeated_deletion_changes_nothing()
    {
        await PrepareAsync();
        await CreateAsync();
        Saved(await SendAsync(Deletion()));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Saved(await SendAsync(Deletion()));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task An_app_without_a_revision_is_deleted()
    {
        await PrepareAsync();
        var usage = await UsageAsync();
        Saved(await SendAsync(await PreparationAsync()));

        Saved(await SendAsync(Deletion(expected: await VersionAsync())));

        Assert.Equal(FunctionAppDesiredState.Deleting, (await AppAsync()).DesiredState);
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await PrepareAsync();
        var app = await CreateAsync();
        await ConnectAsync("first");
        var first = await ConfirmationAsync(app);
        await ConnectAsync("second");
        var both = await ConfirmationAsync(app);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var outdated in new[] { null, first, "invented" })
            Assert.Equal(new FunctionAppConnectionsNotConfirmed(app.Id), Refused(await SendAsync(Deletion(outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Saved(await SendAsync(Deletion(both)));
    }

    /// <summary>The IDs of a command are only the claim of its sender. A user reaches what was authorized by name.</summary>
    [Fact]
    public async Task A_user_cannot_replace_the_authorized_app_with_accepted_IDs()
    {
        await PrepareAsync();
        var other = await CreateAsync("other-app");
        var app = await CreateAsync();
        await PromoteAsync();

        Saved(
            await SendAsync(
                Change(
                    "two",
                    accepted: new AcceptedFunctionConfiguration(
                        other.Id,
                        Id(),
                        new Dictionary<string, string> { [Token] = Id() }.ToImmutableDictionary()))));
        Assert.Equal(2, (await AppAsync()).Revision);

        await ConnectAsync("kept");
        Assert.Equal(
            new FunctionAppConnectionsNotConfirmed(app.Id),
            Refused(await SendAsync(Deletion(accepted: new AcceptedFunctionRemoval(other.Id, [])))));
        var untouched = await AppAsync("other-app");
        Assert.Equal((1, FunctionAppDesiredState.Enabled), (untouched.Revision, untouched.DesiredState));
    }

    [Fact]
    public async Task An_automation_actor_changes_and_deletes_only_an_app_that_it_accepted()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var before = await CountsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Change("two"), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Deletion(), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Creation("another-app"), new Automation()));
        Assert.Equal(
            new FunctionAppNameNotFound(Requested),
            Refused(
                await SendAsync(
                    Change(
                        "two",
                        accepted: new AcceptedFunctionConfiguration(
                            Id(),
                            TestData.DefaultComputeProfileId,
                            new Dictionary<string, string> { [Token] = Id() }.ToImmutableDictionary())),
                    new Automation())));
        Assert.Equal(
            new FunctionAppNameNotFound(Requested),
            Refused(await SendAsync(Deletion(accepted: new AcceptedFunctionRemoval(Id(), [])), new Automation())));

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>A Secret that the user may not read looks like one that does not exist.</summary>
    [Fact]
    public async Task A_user_names_only_a_Secret_that_they_may_read()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var hidden = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        await CreateTokenAsync("hidden-token", hidden.Name, null);
        var own = new ResourceGroupRoles(
        [
            new KeyValuePair<string, TenantRole>((await AppAsync()).ResourceGroupId, TenantRole.Member),
        ]);
        var before = await CountsAsync();

        var answers = new List<string>();
        foreach (var name in new[] { "hidden-token", "absent-token" })
            answers.Add(
                Assert.IsType<PipelineRejected>((await SendAsync(Change("two", secret: name), own)).Value)
                    .Reason
                    .ToString()!.Replace(name, "<secret>", StringComparison.Ordinal));

        Assert.Equal(answers[0], answers[1]);
        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change("two"), own));
    }

    [Fact]
    public async Task A_Secret_without_a_binding_for_the_app_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(await PreparationAsync()));
        var before = await CountsAsync();

        Assert.IsType<FunctionSecretReferenceRejected>(Refused(await SendAsync(Change())));

        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change(secret: null)));
    }

    /// <summary>The Secret is refused after the app, its route and its placement were written.</summary>
    [Fact]
    public async Task A_refused_creation_leaves_nothing()
    {
        await PrepareAsync();
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.IsType<FunctionSecretReferenceRejected>(Refused(await SendAsync(Creation(secret: Token))));
        RefuseAfterWrites = true;
        Assert.IsType<ResourceDeploymentMutationError>(Refused(await SendAsync(Creation())));
        RefuseAfterWrites = false;

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(0, await RevisionCountAsync());
        // The name and the route are still free.
        Saved(await SendAsync(Creation()));
    }

    [Fact]
    public async Task Two_users_who_create_one_app_get_one_app()
    {
        await PrepareAsync();

        var results = await Task.WhenAll(SendAsync(Creation()), SendAsync(Creation()));

        var refused = Assert.Single(
            results,
            result => Assert.IsType<FunctionCommandOutcome>(result.Value).Value is FunctionCommandError);
        Assert.Equal(new FunctionAppNameTaken(Requested), Refused(refused));
        Assert.Equal(1, await FunctionApps.CountDocumentsAsync(FilterDefinition<FunctionApp>.Empty));
    }

    [Fact]
    public async Task Two_apps_that_ask_for_one_route_at_the_same_time_get_it_once()
    {
        await PrepareAsync();
        var route = RouteOf("shared");

        var results = await Task.WhenAll(SendAsync(Creation(route: route)), SendAsync(Creation("another", route)));

        var refused = Assert.Single(
            results,
            result => Assert.IsType<FunctionCommandOutcome>(result.Value).Value is FunctionCommandError);
        Assert.Equal(new FunctionRouteTaken(route), Refused(refused));
        Assert.Equal(1, await FunctionApps.CountDocumentsAsync(FilterDefinition<FunctionApp>.Empty));
    }

    [Fact]
    public async Task An_app_from_Git_is_changed_only_in_its_repository()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await PromoteAsync(Declared);
        var app = await AppAsync(Declared);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.IsType<FunctionAppGitOwnedConfiguration>(Refused(await SendAsync(Change("two", name: Declared))));
        // These are the values of the app already, and the user gets the same answer.
        Assert.IsType<FunctionAppGitOwnedConfiguration>(Refused(await SendAsync(Change(name: Declared))));
        Assert.IsType<FunctionAppGitOwnedConfiguration>(Refused(await SendAsync(Deletion(name: Declared))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(app.Revision, (await AppAsync(Declared)).Revision);
    }

    [Fact]
    public async Task A_paused_target_refuses_only_a_new_app()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var preparation = await PreparationAsync("new-app");
        var targets = Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets");
        await SetOpenAsync(false);
        var before = await CountsAsync();

        Assert.IsType<DeploymentTargetNewWorkloadAdmissionError>(Refused(await SendAsync(preparation)));
        // The pause is the answer before the profile, so it does not tell whether a profile with that name exists.
        foreach (var compute in new[] { "small", "absent" })
            Assert.IsType<DeploymentTargetNewWorkloadAdmissionError>(
                Refused(await SendAsync(Creation("another-app", compute: compute))));

        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change("two")));
        Saved(await SendAsync(Deletion()));
        await SetOpenAsync(true);
        Saved(await SendAsync(preparation));
        Saved(await SendAsync(Creation("another-app")));

        Task SetOpenAsync(bool open) => targets.UpdateOneAsync(
            item => item.Id == TestData.DefaultDeploymentTargetId,
            Builders<DeploymentTarget>.Update.Set(item => item.AcceptsWorkloads, open));
    }

    /// <summary>The reconciler moves the revision of a placement by itself, and that must not refuse a user.</summary>
    [Fact]
    public async Task Progress_of_the_platform_after_the_first_read_refuses_nobody()
    {
        await PrepareAsync();
        var app = await CreateAsync();
        await PromoteAsync();
        var raced = 0;
        AfterPlacementRead = async () =>
        {
            if (raced++ % 2 == 0)
                await DbContext.ResourceDeployments.UpdateOneAsync(
                    item => item.ResourceId == app.Id,
                    Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        };

        Saved(await SendAsync(Change("two", expected: await VersionAsync())));
        Saved(await SendAsync(Deletion(expected: await VersionAsync())));

        Assert.Equal(4, raced);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_placement_that_changes_during_every_attempt_refuses_the_user(bool deletion)
    {
        await PrepareAsync();
        var app = await CreateAsync();
        await PromoteAsync();
        var (counts, usage) = (await CountsAsync(), await UsageAsync());
        var attempts = 0;
        AfterPlacementRead = async () =>
        {
            attempts++;
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.ResourceId == app.Id,
                Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        };

        var refused = Assert.IsType<ResourceDeploymentMutationError>(
            Refused(deletion ? await SendAsync(Deletion()) : await SendAsync(Change("two"))));

        Assert.IsType<ResourceDeploymentChanged>(refused.Value);
        Assert.Equal(3, attempts);
        Assert.Equal(counts, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(1, (await AppAsync()).Revision);
        AfterPlacementRead = null;
        Saved(deletion ? await SendAsync(Deletion()) : await SendAsync(Change("two")));
    }

    /// <summary>A promotion and a failure change the quota that the deletion gives back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deletion_is_accepted_while_a_revision_becomes_active_or_fails(bool promoted)
    {
        await PrepareAsync();
        var usage = await UsageAsync();
        await CreateAsync();
        await PromoteAsync();
        Saved(await SendAsync(Change("two")));
        AfterPlacementRead = async () =>
        {
            AfterPlacementRead = null;
            if (promoted)
                await PromoteAsync();
            else
                await FailFunctionRuntime(await AppAsync());
        };

        Saved(await SendAsync(Deletion(expected: await VersionAsync())));

        Assert.Null(AfterPlacementRead);
        Assert.Equal(FunctionAppDesiredState.Deleting, (await AppAsync()).DesiredState);
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task Another_change_after_the_first_read_refuses_the_user()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var version = await VersionAsync();

        AfterPlacementRead = ChangeAndPromoteAsync;
        Assert.Equal(
            new FunctionAppVersionChanged(version.Id),
            Refused(await SendAsync(Change("two", expected: version))));
        AfterPlacementRead = ChangeAndPromoteAsync;
        Assert.Equal(new FunctionAppRevisionChanged(version.Id), Refused(await SendAsync(Change("two"))));
        version = await VersionAsync();
        AfterPlacementRead = ChangeAndPromoteAsync;
        Assert.Equal(new FunctionAppVersionChanged(version.Id), Refused(await SendAsync(Deletion(expected: version))));

        var app = await AppAsync();
        Assert.Equal((4, FunctionAppDesiredState.Enabled), (app.Revision, app.DesiredState));

        async Task ChangeAndPromoteAsync()
        {
            AfterPlacementRead = null;
            Saved(await SendAsync(Change($"faster-{(await AppAsync()).Revision}")));
            await PromoteAsync();
        }
    }

    [Fact]
    public async Task A_change_that_is_refused_after_its_writes_leaves_nothing_and_gives_its_quota_back()
    {
        await PrepareAsync();
        await CreateAsync();
        await PromoteAsync();
        var state = await StateAsync(Requested);
        var usage = await UsageAsync();
        var change = Change("two");
        change = change with
        {
            Spec = change.Spec with { Scaling = change.Spec.Scaling with { MaxInstances = 4 } },
        };

        RefuseAfterWrites = true;
        Assert.IsType<ResourceDeploymentMutationError>(Refused(await SendAsync(change)));
        RefuseAfterWrites = false;

        Assert.Equal(state, await StateAsync(Requested));
        Assert.Equal(usage, await UsageAsync());
        var reservations = await Fixture.Database
            .GetCollection<QuotaReservation>("QuotaReservations")
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.DoesNotContain(reservations, item => item.State is ActiveQuotaReservationState);
        Saved(await SendAsync(change));
    }

    [Fact]
    public async Task The_value_of_a_Secret_stays_out_of_results_logs_records_and_events()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        List<object?> results =
        [
            (await SendAsync(await PreparationAsync())).Value,
            // The Secret is not bound yet.
            (await SendAsync(Change())).Value,
            (await SendAsync(Binding())).Value,
            (await SendAsync(Change())).Value,
        ];
        await PromoteAsync();
        results.Add((await SendAsync(Change("two"))).Value);
        results.Add((await SendAsync(Deletion())).Value);

        Assert.Equal(1, results.OfType<FunctionCommandOutcome>().Count(item => item.Value is FunctionCommandError));
        await Leaks.AssertNoneAsync(
            Fixture.Database,
            results,
            "log",
            "FunctionApps",
            "FunctionRevisions",
            "OutboxMessages",
            "TenantAuditRecords");
    }

    private async Task<long> RevisionCountAsync() =>
        await FunctionRevisions.CountDocumentsAsync(FilterDefinition<FunctionRevision>.Empty);
}
