// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the web service commands refuse, and what happens when somebody else is faster.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceCommandTests(
    MongoReplicaSetFixture fixture
) : WebServiceCommandTestBase(fixture)
{
    [Fact]
    public async Task Only_the_version_that_the_user_saw_is_changed_and_deleted()
    {
        await PrepareAsync();
        await CreateAsync();
        var first = await VersionAsync();
        Saved(await SendAsync(Change("two", expected: first)));
        var before = await CountsAsync();

        var changed = new WebServiceVersionChanged(first.Id);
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
        var version = await VersionAsync();

        var results = await Task.WhenAll(
            SendAsync(Change("two", expected: version)),
            SendAsync(Change("three", expected: version)));

        var refused = Assert.Single(
            results,
            result => Assert.IsType<WebServiceCommandOutcome>(result.Value).Value is WebServiceCommandError);
        Assert.Equal(new WebServiceVersionChanged(version.Id), Refused(refused));
        Assert.Equal(version.Revision + 1, (await VersionAsync()).Revision);
        Assert.Equal(2, (await ReleasesOfAsync(await ServiceAsync())).Count);
    }

    [Fact]
    public async Task Equal_values_start_no_release_and_store_nothing()
    {
        await PrepareAsync();
        await CreateAsync();
        var state = await StateAsync(Requested);
        var before = await CountsAsync();

        Saved(await SendAsync(Change(expected: await VersionAsync())));

        Assert.Equal(state, await StateAsync(Requested));
        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change("two")));
        Assert.Equal(2, (await ReleasesOfAsync(await ServiceAsync())).Count);
    }

    /// <summary>A hostname or a finished build moves the stored document, and nothing in an open form changes.</summary>
    [Fact]
    public async Task Progress_after_the_first_read_refuses_nobody()
    {
        await PrepareAsync();
        var service = await CreateAsync();
        var raced = 0;
        AfterPlacementRead = async () =>
        {
            switch (raced++ % 3)
            {
                case 0:
                    await DbContext.ResourceDeployments.UpdateOneAsync(
                        item => item.ResourceId == service.Id,
                        Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
                    break;
                case 1:
                    await WebServices.UpdateOneAsync(
                        item => item.Id == service.Id,
                        Builders<WebService>.Update.Inc(item => item.Revision, 1));
                    break;
            }
        };

        Saved(await SendAsync(Change("two", expected: await VersionAsync())));
        Saved(await SendAsync(Deletion(expected: await VersionAsync())));

        Assert.Equal(6, raced);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_placement_that_changes_during_every_attempt_refuses_the_user(bool deletion)
    {
        await PrepareAsync();
        var service = await CreateAsync();
        var (counts, usage) = (await CountsAsync(), await UsageAsync());
        var attempts = 0;
        AfterPlacementRead = async () =>
        {
            attempts++;
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.ResourceId == service.Id,
                Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        };

        var refused = Assert.IsType<ResourceDeploymentMutationError>(
            Refused(deletion ? await SendAsync(Deletion()) : await SendAsync(Change("two"))));

        Assert.IsType<ResourceDeploymentChanged>(refused.Value);
        Assert.Equal(3, attempts);
        Assert.Equal(counts, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(service.Revision, (await ServiceAsync()).Revision);
        AfterPlacementRead = null;
        Saved(deletion ? await SendAsync(Deletion()) : await SendAsync(Change("two")));
    }

    [Fact]
    public async Task Another_change_after_the_first_read_refuses_the_user_who_named_a_version()
    {
        await PrepareAsync();
        await CreateAsync();
        var version = await VersionAsync();

        AfterPlacementRead = ChangeAsync;
        Assert.Equal(
            new WebServiceVersionChanged(version.Id),
            Refused(await SendAsync(Change("two", expected: version))));
        version = await VersionAsync();
        AfterPlacementRead = ChangeAsync;
        Assert.Equal(new WebServiceVersionChanged(version.Id), Refused(await SendAsync(Deletion(expected: version))));
        // Without a version the last writer wins.
        AfterPlacementRead = ChangeAsync;
        Saved(await SendAsync(Change("two")));

        var service = await ServiceAsync();
        Assert.IsType<ActiveWebServiceLifecycle>(service.Lifecycle);
        Assert.Equal("two", Assert.IsType<ImageInfo>(service.Spec.Image).Tag);

        async Task ChangeAsync()
        {
            AfterPlacementRead = null;
            Saved(await SendAsync(Change($"faster-{(await VersionAsync()).Revision}")));
        }
    }

    [Fact]
    public async Task A_repeated_deletion_changes_nothing_and_a_change_is_too_late()
    {
        await PrepareAsync();
        var service = await CreateAsync();
        Saved(await SendAsync(Deletion()));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Saved(await SendAsync(Deletion()));
        Assert.Equal(new WebServiceIsDeleting(service.Id), Refused(await SendAsync(Change("two"))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_prepared_service_is_deleted()
    {
        await PrepareAsync();
        var usage = await UsageAsync();
        Saved(await SendAsync(await PreparationAsync()));

        Saved(await SendAsync(Deletion(expected: await VersionAsync())));

        Assert.IsType<DeletingWebServiceLifecycle>((await ServiceAsync()).Lifecycle);
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await PrepareAsync();
        var service = await CreateAsync();
        await ConnectAsync("first");
        var first = await ConfirmationAsync(service);
        await ConnectAsync("second");
        var both = await ConfirmationAsync(service);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var outdated in new[] { null, first, "invented" })
            Assert.Equal(
                new WebServiceConnectionsNotConfirmed(service.Id),
                Refused(await SendAsync(Deletion(outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Saved(await SendAsync(Deletion(both)));
    }

    /// <summary>The IDs of a command are only the claim of its sender. A user reaches what was authorized by name.</summary>
    [Fact]
    public async Task A_user_cannot_replace_the_authorized_service_with_accepted_IDs()
    {
        await PrepareAsync();
        var other = await CreateAsync("other-service");
        var service = await CreateAsync();

        Saved(
            await SendAsync(
                Change(
                    "two",
                    accepted: new AcceptedWebServiceConfiguration(
                        other.Id,
                        Id(),
                        ImmutableDictionary<string, string>.Empty.Add(Token, Id()),
                        ImmutableDictionary<string, string>.Empty))));
        Assert.Equal("two", Assert.IsType<ImageInfo>((await ServiceAsync()).Spec.Image).Tag);

        await ConnectAsync("kept");
        Assert.Equal(
            new WebServiceConnectionsNotConfirmed(service.Id),
            Refused(await SendAsync(Deletion(accepted: new AcceptedWebServiceRemoval(other.Id, [])))));
        var untouched = await ServiceAsync("other-service");
        Assert.Equal(other.Revision, untouched.Revision);
        Assert.IsType<ActiveWebServiceLifecycle>(untouched.Lifecycle);
    }

    [Fact]
    public async Task An_automation_actor_changes_and_deletes_only_a_service_that_it_accepted()
    {
        await PrepareAsync();
        await CreateAsync();
        var before = await CountsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Change("two"), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Deletion(), new Automation()));
        Assert.Equal(
            new WebServiceNameNotFound(Requested),
            Refused(
                await SendAsync(
                    Change(
                        "two",
                        accepted: new AcceptedWebServiceConfiguration(
                            Id(),
                            TestData.DefaultComputeProfileId,
                            ImmutableDictionary<string, string>.Empty.Add(Token, Id()),
                            ImmutableDictionary<string, string>.Empty)),
                    new Automation())));
        Assert.Equal(
            new WebServiceNameNotFound(Requested),
            Refused(await SendAsync(Deletion(accepted: new AcceptedWebServiceRemoval(Id(), [])), new Automation())));

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>A Secret that the user may not read looks like one that does not exist.</summary>
    [Fact]
    public async Task A_user_names_only_a_Secret_that_they_may_read()
    {
        await PrepareAsync();
        var service = await CreateAsync();
        var hidden = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        await CreateTokenAsync("hidden-token", hidden.Name, null);
        var own = RoleIn(service);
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
    public async Task A_Secret_without_a_binding_for_the_service_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(await PreparationAsync()));
        var before = await CountsAsync();

        var refused = Assert.IsType<WebServiceDependencyUnavailable>(Refused(await SendAsync(Change())));

        Assert.IsType<ConsumerSecretReferenceUnavailable>(refused.Cause.Value);
        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change(secret: null)));
    }

    /// <summary>
    ///     A reader may use a service without seeing the other end of its connection. Null keeps such a reference, and
    ///     only an unchanged one: no answer tells more than the user sent.
    /// </summary>
    [Fact]
    public async Task A_connection_without_a_name_is_kept_and_never_changed()
    {
        await PrepareAsync();
        await ApplyFilesAsync([.. Groups(), HiddenCache], "hidden");
        var service = await CreateAsync();
        await ConnectAsync("cache", cache: "hidden-cache");
        var named = new WebServiceConnectionValue("cache", "Host");
        Saved(await SendAsync(With(Change("two"), ("CACHE", named))));
        var stored = (await ServiceAsync()).Spec.Config.ConnectionEnvironmentReferences["CACHE"];
        var before = await CountsAsync();
        // This user sees the group of the service and not the group of the cache.
        var own = RoleIn(service);

        Assert.IsType<PipelineRejected>((await SendAsync(With(Change("three"), ("CACHE", named)), own)).Value);
        foreach (var (variable, value) in new[]
                 {
                     ("CACHE", new WebServiceConnectionValue(null, "Port")),
                     ("OTHER", new WebServiceConnectionValue(null, "Host")),
                     ("CACHE", new WebServiceConnectionValue(null, "Configuration", "ssl")),
                 })
            Assert.Equal(
                new WebServiceConnectionNameRequired(variable),
                Refused(await SendAsync(With(Change("three"), (variable, value)), own)));
        Assert.Equal(before, await CountsAsync());

        Saved(await SendAsync(With(Change("three"), ("CACHE", new WebServiceConnectionValue(null, "Host"))), own));
        Assert.Equal(stored, (await ServiceAsync()).Spec.Config.ConnectionEnvironmentReferences["CACHE"]);
        // A request without the field keeps all of them, and an empty one removes them.
        Saved(await SendAsync(Change("four")));
        Assert.Equal(stored, (await ServiceAsync()).Spec.Config.ConnectionEnvironmentReferences["CACHE"]);
        // The kept name cannot be a variable or a Secret at the same time, or no pod could start.
        foreach (var colliding in new Func<WebServiceConfiguration, WebServiceConfiguration>[]
                 {
                     config => config with { EnvironmentVariables = config.EnvironmentVariables.Add("CACHE", "own") },
                     config => config with
                     {
                         SecretEnvironmentReferences = config.SecretEnvironmentReferences.Add(
                             "CACHE",
                             new WebServiceSecretKey(Token, "token")),
                     },
                 })
        {
            Assert.Equal(
                new WebServiceKeptConnectionConflict("CACHE"),
                Refused(await SendAsync(Configured(colliding))));
            Saved(
                await SendAsync(Configured(config => colliding(config) with { ConnectionEnvironmentReferences = [] })));
            Saved(await SendAsync(With(Change("four"), ("CACHE", named))));
        }

        // Together with the kept connection there would be one reference too many.
        Assert.Equal(
            new WebServiceKeptConnectionConflict(null),
            Refused(
                await SendAsync(
                    Configured(config => config with
                    {
                        SecretEnvironmentReferences = Enumerable.Range(0, 64)
                            .ToImmutableDictionary(
                                index => $"TOKEN_{index}",
                                _ => new WebServiceSecretKey(Token, "token")),
                    }))));

        Saved(await SendAsync(With(Change("four"))));
        Assert.Empty((await ServiceAsync()).Spec.Config.ConnectionEnvironmentReferences);

        ConfigureWebService Configured(Func<WebServiceConfiguration, WebServiceConfiguration> configure)
        {
            var change = Change("four");
            return change with { Spec = change.Spec with { Config = configure(change.Spec.Config) } };
        }
    }

    [Fact]
    public async Task A_built_image_is_kept_and_cannot_be_named()
    {
        await PrepareAsync();
        var service = await CreateAsync();
        var own = Change("two");
        var withoutImage = own with { Spec = own.Spec with { Image = null } };
        Assert.Equal(
            new WebServiceImageMismatched(service.Id, WebServiceImageMismatch.ImageRequired),
            Refused(await SendAsync(withoutImage)));

        var delivered = DeliveredSourceBuildImage.Create(
            Id(),
            new ImageInfo("registry.test", "tenant/application", "built", "pull"),
            "sha256:" + new string('d', 64),
            Id(),
            1);
        await WebServices.UpdateOneAsync(
            item => item.Id == service.Id,
            Builders<WebService>.Update.Set(item => item.Spec.Image, delivered));
        var before = await CountsAsync();
        Assert.Equal(
            new WebServiceImageMismatched(service.Id, WebServiceImageMismatch.ImageComesFromBuild),
            Refused(await SendAsync(own)));
        Assert.Equal(before, await CountsAsync());

        var change = Change(mode: "changed");
        Saved(await SendAsync(change with { Spec = change.Spec with { Image = null } }));
        var changed = await ServiceAsync();
        Assert.Equal(delivered, changed.Spec.Image);
        Assert.Equal("changed", changed.Spec.Config.EnvironmentVariables["APP_MODE"]);
    }

    [Fact]
    public async Task A_service_that_waits_for_its_first_build_is_changed_without_a_release()
    {
        await PrepareAsync();
        var configurationId = Id();
        var preparation = await PreparationAsync();
        Saved(
            await SendAsync(
                preparation with
                {
                    Spec = preparation.Spec with { Image = null },
                    Accepted = preparation.Accepted with { BuildConfigurationId = configurationId },
                }));
        Assert.IsType<SecretSaved>(Assert.IsType<SecretCommandOutcome>((await SendAsync(Binding())).Value).Value);
        Saved(await SendAsync(WithoutImage("production")));
        var waiting = await ServiceAsync();
        Assert.IsType<AwaitingFirstArtifactWebServiceLifecycle>(waiting.Lifecycle);

        Saved(await SendAsync(WithoutImage("changed", new ResourceVersion(waiting.Id, waiting.ConfigurationRevision))));

        var changed = await ServiceAsync();
        Assert.IsType<AwaitingFirstArtifactWebServiceLifecycle>(changed.Lifecycle);
        Assert.Equal(configurationId, Assert.IsType<PendingSourceBuildImage>(changed.Spec.Image).ConfigurationId);
        Assert.Equal("changed", changed.Spec.Config.EnvironmentVariables["APP_MODE"]);
        Assert.Equal(waiting.ConfigurationRevision + 1, changed.ConfigurationRevision);
        Assert.IsType<PreparedResourceDeploymentState>((await PlacementAsync(Requested)).State);
        Assert.Empty(await ReleasesOfAsync(changed));

        // A queued build would deliver to a service that is gone.
        var job = SourceBuildJobFactory.CreateManual(
            Data.TenantId,
            changed.ResourceGroupId,
            configurationId,
            Id(),
            changed.Id,
            "main",
            "abc123",
            new SourceBuildInputVersion(1, 1, 1),
            new SourceBuildRecipe("FROM scratch"),
            Data.UserId,
            null,
            new SourceBuildJobFactory.CreateOptions(Id(), DateTime.UtcNow));
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        var before = await CountsAsync();
        Assert.IsType<SourceBuildWebServiceHasActiveJobs>(Refused(await SendAsync(Deletion())));
        Assert.Equal(before, await CountsAsync());

        await DbContext.SourceBuildJobs.ReplaceOneAsync(
            item => item.Id == job.Id,
            job.Fail(SourceBuildPhase.Queued, "test", "finished", DateTime.UtcNow));
        Saved(await SendAsync(Deletion()));

        ConfigureWebService WithoutImage(string mode, ResourceVersion? expected = null)
        {
            var change = Change(mode: mode, expected: expected);
            return change with { Spec = change.Spec with { Image = null } };
        }
    }

    [Theory]
    [InlineData("other.test", "application")]
    [InlineData("example.test", "other")]
    public async Task The_registry_access_stays_only_with_the_same_repository(string server, string repository)
    {
        await PrepareAsync();
        var service = await CreateAsync();
        await WebServices.UpdateOneAsync(
            item => item.Id == service.Id,
            Builders<WebService>.Update.Set(
                item => item.Spec.Image,
                new ImageInfo("example.test", "application", "one", "registry-access")));

        Saved(await SendAsync(Change("two")));
        Assert.Equal(
            new ImageInfo("example.test", "application", "two", "registry-access"),
            (await ServiceAsync()).Spec.Image);

        var other = Change("two");
        Saved(
            await SendAsync(
                other with
                {
                    Spec = other.Spec with { Image = new WebServiceImageReference(server, repository, "two") },
                }));
        Assert.Equal(new ImageInfo(server, repository, "two", null), (await ServiceAsync()).Spec.Image);
    }

    [Fact]
    public async Task A_service_from_Git_is_changed_only_in_its_repository()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        var service = await ServiceAsync(Declared);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var command in new IMediatorRequest<WebServiceCommandOutcome>[]
                 {
                     Change("two", name: Declared), Change(name: Declared), Deletion(name: Declared),
                 })
            Assert.Equal(
                WebServiceUpdateConflictReason.GitOwnedConfiguration,
                Assert.IsType<WebServiceUpdateConflict>(Refused(await SendAsync(command))).Reason);
        // Waiting for the build configuration would not help either.
        await WebServices.UpdateOneAsync(
            item => item.Id == service.Id,
            Builders<WebService>.Update.Set(item => item.Spec.Image, new UnboundSourceBuildImage()));
        Assert.Equal(
            WebServiceUpdateConflictReason.GitOwnedConfiguration,
            Assert.IsType<WebServiceUpdateConflict>(Refused(await SendAsync(Change("two", name: Declared)))).Reason);

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(service.Revision, (await ServiceAsync(Declared)).Revision);
    }

    [Fact]
    public async Task A_paused_target_refuses_a_new_service_and_a_new_public_address()
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        await CreateAsync();
        var preparation = await PreparationAsync("new-service");
        await SetOpenAsync(false);
        var before = await CountsAsync();

        Assert.IsType<DeploymentTargetNewWorkloadAdmissionError>(Refused(await SendAsync(preparation)));
        Assert.IsType<DeploymentTargetPublicIngressAdmissionError>(
            Refused(await SendAsync(Change(exposure: WebServiceExposureMode.Public))));

        Assert.Equal(before, await CountsAsync());
        Saved(await SendAsync(Change("two")));
        await SetOpenAsync(true);
        Saved(await SendAsync(preparation));
        Saved(await SendAsync(Change("two", exposure: WebServiceExposureMode.Public)));
        await SetOpenAsync(false);
        Saved(await SendAsync(Change("three", exposure: WebServiceExposureMode.Public)));
        Saved(await SendAsync(Deletion()));

        Task SetOpenAsync(bool open) => Fixture.Database
            .GetCollection<DeploymentTarget>("DeploymentTargets")
            .UpdateOneAsync(
                item => item.Id == TestData.DefaultDeploymentTargetId,
                Builders<DeploymentTarget>.Update.Set(item => item.AcceptsWorkloads, open));
    }

    [Fact]
    public async Task A_change_that_is_refused_after_its_writes_leaves_nothing_and_gives_its_quota_back()
    {
        await PrepareAsync();
        await CreateAsync();
        var state = await StateAsync(Requested);
        var usage = await UsageAsync();

        RefuseAfterWrites = true;
        Assert.IsType<ResourceDeploymentMutationError>(Refused(await SendAsync(Change("two", replicas: 4))));
        RefuseAfterWrites = false;

        Assert.Equal(state, await StateAsync(Requested));
        Assert.Equal(usage, await UsageAsync());
        var reservations = await Fixture.Database
            .GetCollection<QuotaReservation>("QuotaReservations")
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.DoesNotContain(reservations, item => item.State is ActiveQuotaReservationState);
        Saved(await SendAsync(Change("two", replicas: 4)));
    }

    [Theory]
    [InlineData(5, 2, "cpu", 80)]
    [InlineData(0, 2, "cpu", 80)]
    [InlineData(1, 1001, "cpu", 80)]
    [InlineData(1, 2, "disk", 80)]
    [InlineData(1, 2, "memory", 0)]
    public void Autoscaling_needs_possible_limits(
        int minimum,
        int maximum,
        string metric,
        int target)
    {
        var validator = new WebServiceCommandSpecValidator();
        var spec = Spec("one", "production", Token);

        Assert.False(validator.Validate(spec with { Autoscaling = Scaling(minimum, maximum, metric, target) }).IsValid);
        Assert.True(validator.Validate(spec with { Autoscaling = Scaling(1, 2, "cpu", 80) }).IsValid);

        static AutoscalingSpecDto Scaling(
            int minimum,
            int maximum,
            string metric,
            int target) => new(minimum, maximum, new AutoscalingMetricDto(metric, target));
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
            (await SendAsync(Change("two"))).Value,
            (await SendAsync(Deletion())).Value,
        ];

        Assert.Equal(1, results.OfType<WebServiceCommandOutcome>().Count(item => item.Value is WebServiceCommandError));
        await Leaks.AssertNoneAsync(
            Fixture.Database,
            results,
            "log",
            "WebServices",
            "WebServiceReleases",
            "OutboxMessages",
            "TenantAuditRecords");
    }

    private static ManifestFile HiddenCache { get; } = new(
        "hidden.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: { name: hidden-group }
        spec: { description: Another team }
        ---
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: RedisService
        metadata: { name: hidden-cache }
        spec:
          resourceGroup: hidden-group
          placement: { computeProfile: small }
          storage: { sizeGb: 4, profile: redis-storage }
        """);

    private static ResourceGroupRoles RoleIn(WebService service) => new(
    [
        new KeyValuePair<string, TenantRole>(service.ResourceGroupId, TenantRole.Member),
    ]);
}
