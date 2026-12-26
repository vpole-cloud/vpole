// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Domain;
using Pole.Observation;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceDeploymentHealthApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Viewer_operations_preserve_partial_states_and_exact_scope_without_native_messages()
    {
        var ready = Create(Data.TenantId);
        var failed = Create(Data.TenantId) with
        {
            ResourceGroupId = ready.ResourceGroupId,
            State = new FailedResourceDeploymentState(
                1,
                ResourceDeploymentOperation.Apply,
                "KubernetesApplyFailed",
                "secret-canary-private-native-message",
                true,
                2,
                DateTime.UtcNow,
                DateTime.UtcNow.AddMinutes(1)),
        };
        var foreign = Create(ObjectId.GenerateNewId().ToString()) with
        {
            ResourceGroupId = ready.ResourceGroupId,
        };
        await Fixture.DbContext.ResourceDeployments.InsertManyAsync([ready, failed, foreign]);
        var tenant = await Fixture.DbContext.Tenants.Find(x => x.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer)),
            });
        var uri
            = $"/api/v1/resource-deployments/operations?resourceGroupId={ready.ResourceGroupId.ToUpperInvariant()}&pageNumber=1&pageSize=1";
        var page = (await Client.GetFromJsonAsync<ResourceDeploymentOperationsPage>(uri))!;
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(1, page.Counts.Applied);
        Assert.Equal(1, page.Counts.Retrying);
        Assert.Equal(0, page.Counts.Failed);
        Assert.Single(page.Items);
        Assert.DoesNotContain(foreign.Id, await Client.GetStringAsync(uri));
        var exact
            = $"/api/v1/resource-deployments/operations?resourceType=pole%2Fhealth-test&resourceId={failed.ResourceId}";
        var failure = Assert.Single((await Client.GetFromJsonAsync<ResourceDeploymentOperationsPage>(exact))!.Items);
        Assert.True(failure.Retryable);
        Assert.Equal(2, failure.AttemptCount);
        Assert.Equal("Failed", failure.Phase);
        Assert.DoesNotContain("secret-canary", await Client.GetStringAsync(exact));
        Assert.DoesNotContain("private-native-namespace", await Client.GetStringAsync(exact));
        var observation
            = (await Client.GetFromJsonAsync<ResourceDeploymentObservationDto>(
                $"/api/v1/resource-deployments/{failed.Id}/observation"))!;
        Assert.Equal("Unsupported", Assert.IsType<UnavailableWorkloadObservation>(observation.Observation).Reason);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await Client.GetAsync($"/api/v1/resource-deployments/{foreign.Id}/observation")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await Client.PostAsync(
                $"/api/v1/resource-deployments/{failed.Id}/retry?expectedRevision=1&expectedOperation=Apply",
                null)).StatusCode);
    }

    [Fact]
    public async Task Totals_count_every_deployment_once_and_agree_with_the_rows()
    {
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
        var claimId = ObjectId.GenerateNewId().ToString();
        var groupId = ObjectId.GenerateNewId().ToString();
        const ResourceDeploymentOperation apply = ResourceDeploymentOperation.Apply;
        const ResourceDeploymentOperation delete = ResourceDeploymentOperation.Delete;

        FailedResourceDeploymentState Failed(bool retryable) => new(
            1,
            apply,
            "KubernetesApplyFailed",
            "private",
            retryable,
            3,
            now,
            now.AddMinutes(1));

        (string Total, int FailedAttempts, DateTime? RetryAtUtc, ResourceDeploymentState State)[] cases =
        [
            ("waiting", 0, null, new PreparedResourceDeploymentState(1)),
            ("waiting", 0, null, new WaitingForRuntimeCellResourceDeploymentState(1, now)),
            ("accepted", 0, null, new PendingResourceDeploymentState(1, apply, 0, now)),
            ("retrying", 2, null, new PendingResourceDeploymentState(1, apply, 2, now)),
            ("running", 0, null, new ReconcilingResourceDeploymentState(1, apply, claimId, 1, now, now.AddMinutes(5))),
            ("retrying", 1, null,
                new ReconcilingResourceDeploymentState(1, delete, claimId, 2, now, now.AddMinutes(5))),
            ("applied", 0, null, new AppliedResourceDeploymentState(1, now)),
            ("retrying", 3, now.AddMinutes(1), Failed(retryable: true)),
            ("failed", 3, null, Failed(retryable: false)),
        ];
        var stored = cases.Select(item => (item.Total, item.FailedAttempts, item.RetryAtUtc,
                Deployment: Create(Data.TenantId) with { ResourceGroupId = groupId, State = item.State }))
            .ToArray();
        await Fixture.DbContext.ResourceDeployments.InsertManyAsync(stored.Select(item => item.Deployment));

        var page = (await Client.GetFromJsonAsync<ResourceDeploymentOperationsPage>(
            $"/api/v1/resource-deployments/operations?resourceGroupId={groupId}&pageNumber=1&pageSize=50"))!;

        long Expected(string total) => cases.LongCount(item => item.Total == total);
        Assert.Equal(
            new ResourceDeploymentOperationCounts(
                Waiting: Expected("waiting"),
                Accepted: Expected("accepted"),
                Running: Expected("running"),
                Applied: Expected("applied"),
                Retrying: Expected("retrying"),
                Failed: Expected("failed")),
            page.Counts);
        Assert.Equal(cases.Length, page.TotalCount);
        Assert.All(
            stored,
            item =>
            {
                var row = Assert.Single(page.Items, row => row.Deployment.Id == item.Deployment.Id);
                Assert.Equal(item.FailedAttempts, row.Deployment.Placement.FailedAttempts);
                Assert.Equal(item.RetryAtUtc is not null, row.Deployment.Placement.Retryable);
                Assert.Equal(item.RetryAtUtc, row.Deployment.Placement.RetryNotBeforeUtc);
                Assert.Equal(item.RetryAtUtc, row.RetryNotBeforeUtc);
            });
    }

    [Theory]
    [InlineData("resourceType=invalid&resourceId=507f1f77bcf86cd799439011")]
    [InlineData("resourceType=pole%2Fhealth-test")]
    [InlineData("resourceId=507f1f77bcf86cd799439011")]
    [InlineData("pageSize=51")]
    [InlineData("pageNumber=0")]
    public async Task Operations_reject_unbounded_or_ambiguous_query(string query) => Assert.Equal(
        HttpStatusCode.BadRequest,
        (await Client.GetAsync($"/api/v1/resource-deployments/operations?{query}")).StatusCode);

    [Fact]
    public async Task Viewer_diagnostics_are_tenant_scoped_and_unsupported_is_explicit_without_native_placement()
    {
        var owned = Create(Data.TenantId);
        var foreign = Create(ObjectId.GenerateNewId().ToString());
        await Fixture.DbContext.ResourceDeployments.InsertManyAsync([owned, foreign]);
        var tenant = await Fixture.DbContext.Tenants.Find(x => x.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer)),
            });
        var uri = $"/api/v1/resource-deployments/{owned.Id.ToUpperInvariant()}/diagnostics";
        var value = (await Client.GetFromJsonAsync<ResourceDeploymentDiagnosticsDto>(uri))!;
        Assert.Equal(owned.Id, value.DeploymentId);
        Assert.Equal(owned.ResourceId, value.ResourceId);
        Assert.Equal("Unsupported", Assert.IsType<UnavailableWorkloadDiagnostics>(value.Diagnostics).Reason);
        var json = await Client.GetStringAsync(uri);
        Assert.DoesNotContain("private-native-namespace", json);
        Assert.DoesNotContain(owned.ResolvedPlacement.DeploymentTargetId, json);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await Client.GetAsync($"/api/v1/resource-deployments/{foreign.Id}/diagnostics")).StatusCode);
        Client.DefaultRequestHeaders.Remove(TenantHeaders.TenantId);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync(uri)).StatusCode);
    }

    [Fact]
    public async Task Observation_discards_native_evidence_when_persisted_revision_changes_during_read()
    {
        var deployment = Create(Data.TenantId);
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(deployment);
        var fake = new TestObserver(async snapshot =>
        {
            Assert.Equal(deployment.ResolvedPlacement.DeploymentTargetId, snapshot.Placement.DeploymentTargetId);
            Assert.Equal(deployment.TenantId, snapshot.TenantId);
            await Fixture.DbContext.ResourceDeployments.UpdateOneAsync(
                x => x.Id == deployment.Id,
                Builders<ResourceDeployment>.Update.Inc(x => x.Revision, 1));
            return new ObservedWorkload(true, true, 1, 1, 1, 1, 1, false, [], [], null);
        });
        using var services = new ServiceCollection().AddSingleton(fake).BuildServiceProvider();
        var persistence = new ResourceDeploymentOperationsPersistence(
            Fixture.DbContext.ResourceDeployments,
            (request, _) => Task.FromResult<RegisteredResource?>(null),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
            TimeProvider.System);
        var catalog = new ResourceDeploymentObserverCatalog(
        [
            ResourceDeploymentObserverDescriptor.Create<TestObserver>(ResourceTypeId.Create(deployment.ResourceType)),
        ]);
        var contexts = new ResourceDeploymentObservationContextLoader(
            persistence,
            catalog,
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))));
        var shared = new ResourceDeploymentSharedObservationReader(
            new ObservationTestStore(),
            contexts,
            new ResourceDeploymentObservationOptions
            {
                Enabled = false,
            });
        using var reads = new ObservationReadBudget(TimeProvider.System);
        var result = await new ObserveResourceDeployment(catalog, services, TimeProvider.System, shared, reads)
            .InvokeAsync(deployment, CancellationToken.None);
        Assert.Equal("Superseded", Assert.IsType<UnavailableWorkloadObservation>(result.Observation).Reason);
    }

    [Fact]
    public async Task
        Disabled_shared_reads_pin_retained_version_before_native_read_and_never_forward_label_old_evidence()
    {
        var deployment = Create(Data.TenantId);
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(deployment);
        var store = new ObservationTestStore { Version = 7 };
        var fake = new TestObserver(_ =>
        {
            store.Version = 11; // Represents a committed hint while this native read was in flight.
            return Task.FromResult<WorkloadObservation>(
                new ObservedWorkload(true, true, 1, 1, 1, 1, 1, false, [], [], null));
        });
        using var services = new ServiceCollection().AddSingleton(fake).BuildServiceProvider();
        var persistence = new ResourceDeploymentOperationsPersistence(
            Fixture.DbContext.ResourceDeployments,
            (request, _) => Task.FromResult<RegisteredResource?>(null),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
            TimeProvider.System);
        var catalog = new ResourceDeploymentObserverCatalog(
        [
            ResourceDeploymentObserverDescriptor.Create<TestObserver>(ResourceTypeId.Create(deployment.ResourceType)),
        ]);
        var contexts = new ResourceDeploymentObservationContextLoader(
            persistence,
            catalog,
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))));
        var shared = new ResourceDeploymentSharedObservationReader(
            store,
            contexts,
            new ResourceDeploymentObservationOptions
            {
                Enabled = false,
            });
        using var reads = new ObservationReadBudget(TimeProvider.System);
        var result = await new ObserveResourceDeployment(catalog, services, TimeProvider.System, shared, reads)
            .InvokeAsync(deployment, CancellationToken.None);
        Assert.IsType<ObservedWorkload>(result.Observation);
        Assert.Equal(7, result.ObservationVersion);
        Assert.Equal(11, store.Version);
    }

    private static ResourceDeployment Create(string tenantId)
    {
        var now = DateTime.UtcNow;
        var deployment = ResourceDeploymentFactory.Create(
            tenantId,
            ResourceTypeId.Create("pole/health-test"),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ResolvedResourcePlacement.Create(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                "private-native-namespace",
                1,
                1,
                null,
                null,
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                CreatedAtUtc = now,
            });
        return deployment with
        {
            State = new AppliedResourceDeploymentState(1, now),
            ObservedGeneration = 1,
        };
    }

    private sealed class TestObserver(
        Func<ResourceDeploymentReconciliationSnapshot, Task<WorkloadObservation>> observe
    ) : IResourceDeploymentObserver
    {
        public Task<WorkloadObservation> ObserveAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken cancellationToken = default) => observe(deployment);
    }
}
