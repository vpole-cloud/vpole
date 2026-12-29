// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed partial class ResourceConnectionMutationIntegrationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private IMongoCollection<ResourceConnection> Connections =>
        Fixture.Database.GetCollection<ResourceConnection>("ResourceConnections");

    private IMongoCollection<WebService> WebServices => Fixture.Database.GetCollection<WebService>("WebServices");

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Fact]
    public async Task Logical_connection_fields_follow_a_moved_destination_and_reject_revoked_or_foreign_source()
    {
        var connection = await CreateWebConnectionAsync();
        var source = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == connection.SourceResourceId)
            .SingleAsync();
        var destination = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == connection.DestinationResourceId)
            .SingleAsync();
        ResourceConnectionValueReference[] references = [new(connection.Id, "Host"), new(connection.Id, "Port")];
        var resolver = Services.GetRequiredService<ResolveResourceConnectionReferences>();
        var first = Assert.IsType<ResolvedResourceConnectionValues>((await ResolveAsync()).Value);
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == destination.Id,
            destination with
            {
                ResolvedPlacement = destination.ResolvedPlacement with { KubernetesNamespace = "moved-namespace" },
            });
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<ResourceConnectionTopologyValid>(
            (await Services.GetRequiredService<ReconcileConnectionsForResource>()(
                new ReconcileConnectionsForResourceRequest(
                    TenantId: Data.TenantId,
                    ResourceType: WebServiceResourceDeployment.ResourceType,
                    ResourceId: connection.SourceResourceId),
                session: session)).Value);
        Assert.IsType<ResourceConnectionReferencesAdmitted>(
            (await Services.GetRequiredService<AdmitResourceConnectionReferences>()(
                new AdmitResourceConnectionReferencesRequest(
                    TenantId: Data.TenantId,
                    SourceType: WebServiceResourceDeployment.ResourceType,
                    SourceId: connection.SourceResourceId,
                    References: references),
                session: session,
                ct: default)).Value);
        await session.CommitTransactionAsync();
        var refreshed = await LoadConnectionAsync(connection.Id);
        var second = Assert.IsType<ResolvedResourceConnectionValues>((await ResolveAsync()).Value);
        Assert.NotEqual(
            first.Values.Single(item => item.Reference.ValueKind == "Host").Value,
            second.Values.Single(item => item.Reference.ValueKind == "Host").Value);
        Assert.Equal(
            "80",
            first.Values.Single(item => item.Reference.ValueKind == "Port").Value); // Target port is 8080.
        var destinationService
            = await WebServices.Find(item => item.Id == connection.DestinationResourceId).SingleAsync();
        var changedSpec = destinationService.Spec with
        {
            Config = destinationService.Spec.Config with
            {
                PortMappings = [new PortMapping(81, "8080", "TCP", "http")],
            },
        };
        await WebServices.ReplaceOneAsync(
            item => item.Id == destinationService.Id,
            destinationService with { Spec = changedSpec });
        Assert.Equal(
            "EndpointChanged",
            Assert.IsType<ResourceConnectionReferencesUnavailable>(
                    (await resolver(
                        new ResolveResourceConnectionReferencesRequest(
                            TenantId: Data.TenantId,
                            SourceType: WebServiceResourceDeployment.ResourceType,
                            SourceId: connection.SourceResourceId,
                            DeploymentId: source.Id,
                            References: references),
                        ct: default)).Value)
                .ReasonCode);
        await WebServices.ReplaceOneAsync(item => item.Id == destinationService.Id, destinationService);
        Assert.IsType<ResourceConnectionReferencesUnavailable>(
            (await resolver(
                new ResolveResourceConnectionReferencesRequest(
                    TenantId: Data.TenantId,
                    SourceType: WebServiceResourceDeployment.ResourceType,
                    SourceId: connection.DestinationResourceId,
                    DeploymentId: destination.Id,
                    References: references),
                ct: default)).Value);
        Assert.IsType<ResourceConnectionReferencesUnavailable>(
            (await resolver(
                new ResolveResourceConnectionReferencesRequest(
                    TenantId: ObjectId.GenerateNewId().ToString(),
                    SourceType: WebServiceResourceDeployment.ResourceType,
                    SourceId: connection.SourceResourceId,
                    DeploymentId: source.Id,
                    References: references),
                ct: default)).Value);
        await Connections.ReplaceOneAsync(item => item.Id == connection.Id, refreshed.BeginDeletion(DateTime.UtcNow));
        Assert.IsType<ResourceConnectionReferencesUnavailable>(
            (await resolver(
                new ResolveResourceConnectionReferencesRequest(
                    TenantId: Data.TenantId,
                    SourceType: WebServiceResourceDeployment.ResourceType,
                    SourceId: connection.SourceResourceId,
                    DeploymentId: source.Id,
                    References: references),
                ct: default)).Value);

        Task<ResolveResourceConnectionReferencesOutcome> ResolveAsync() => resolver(
            new ResolveResourceConnectionReferencesRequest(
                TenantId: Data.TenantId,
                SourceType: WebServiceResourceDeployment.ResourceType,
                SourceId: connection.SourceResourceId,
                DeploymentId: source.Id,
                References: references),
            ct: default);
    }

    [Fact]
    public async Task PlacementDeletion_RejectsBrokenConnection_AndCallerAbortRestoresAllWrites()
    {
        var connection = await CreateWebConnectionAsync();
        var destinationId = connection.DestinationResourceId;
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == destinationId)
            .SingleAsync();
        var registrationBefore = await DbContext.ResourceRegistrations
            .Find(item => item.ResourceId == destinationId)
            .SingleAsync();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();

        var result = await Services.GetRequiredService<RequestExactResourceDeploymentDeletion>()(
            new ResourceDeploymentExactMutationRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                destinationId,
                deployment.Id,
                deployment.Revision,
                new ComputeProfileReference(deployment.ResolvedPlacement.Compute.ComputeProfileId)),
            session);

        var error = Assert.IsType<ResourceDeploymentMutationError>(result.Value);
        var conflict = Assert.IsType<ResourceDeploymentConnectionConflict>(error.Value);
        Assert.Equal(connection.Id, conflict.ConnectionId);
        await session.AbortTransactionAsync();
        var unchanged = await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Apply, unchanged.DesiredOperation);
        Assert.Equal(deployment.Revision, unchanged.Revision);
        Assert.Equal(connection.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
        var registrationAfter = await DbContext.ResourceRegistrations
            .Find(item => item.ResourceId == destinationId)
            .SingleAsync();
        Assert.Equal(registrationBefore.ReferenceFence, registrationAfter.ReferenceFence);
        Assert.Equal(
            0,
            await DbContext.CountOutboxMessagesAsync(
                Data.TenantId,
                "pole.resource-connections/v1/resource-connection-reconciliation-requested"));
    }

    [Fact]
    public async Task RemovingLastSourcePlacement_ReportsExactConflict_AndAbortRestoresPlacement()
    {
        var connection = await CreateWebConnectionAsync();
        var sourceId = connection.SourceResourceId;
        var deployment = await DbContext.ResourceDeployments.Find(item => item.ResourceId == sourceId).SingleAsync();
        var registrationBefore = await DbContext.ResourceRegistrations
            .Find(item => item.ResourceId == sourceId)
            .SingleAsync();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.NotNull(
            await Services.GetRequiredService<FenceRegisteredResource>()(
                new FenceRegisteredResourceRequest(
                    TenantId: Data.TenantId,
                    ResourceTypeId: WebServiceResourceDeployment.ResourceType,
                    ResourceId: sourceId),
                session: session));
        await DbContext.ResourceDeployments.DeleteOneAsync(session, item => item.Id == deployment.Id);

        var result = await Services.GetRequiredService<ReconcileConnectionsForResource>()(
            new ReconcileConnectionsForResourceRequest(
                TenantId: Data.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: sourceId),
            session: session);

        Assert.Equal(connection.Id, Assert.IsType<ResourceConnectionSourceHasNoPlacements>(result.Value).ConnectionId);
        await session.AbortTransactionAsync();
        Assert.NotNull(
            await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleOrDefaultAsync());
        Assert.Equal(
            registrationBefore.ReferenceFence,
            (await DbContext.ResourceRegistrations.Find(item => item.ResourceId == sourceId).SingleAsync())
            .ReferenceFence);
        Assert.Equal(connection.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
    }

    [Fact]
    public async Task RemovingEndpoint_ReportsExactConflict_AndAbortRestoresEndpoint()
    {
        var connection = await CreateWebConnectionAsync();
        var current = await WebServices.Find(item => item.Id == connection.DestinationResourceId).SingleAsync();
        var replacement = current.UpdateDesiredState(
            current.Spec with { Config = current.Spec.Config with { PortMappings = [] } },
            current.Tags);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.NotNull(
            await Services.GetRequiredService<FenceRegisteredResource>()(
                new FenceRegisteredResourceRequest(
                    TenantId: Data.TenantId,
                    ResourceTypeId: WebServiceResourceDeployment.ResourceType,
                    ResourceId: current.Id),
                session: session));
        await WebServices.ReplaceOneAsync(session, item => item.Id == current.Id, replacement);

        var result = await Services.GetRequiredService<ReconcileConnectionsForResource>()(
            new ReconcileConnectionsForResourceRequest(
                TenantId: Data.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: current.Id),
            session: session);

        Assert.Equal(connection.Id, Assert.IsType<ResourceConnectionEndpointMissing>(result.Value).ConnectionId);
        await session.AbortTransactionAsync();
        var unchanged = await WebServices.Find(item => item.Id == current.Id).SingleAsync();
        Assert.Equal(current.Revision, unchanged.Revision);
        Assert.Equal("http", Assert.Single(unchanged.Spec.Config.PortMappings).Name);
        Assert.Equal(connection.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
    }

    [Fact]
    public async Task DeletingDestination_ReportsExactConflict_AndAbortRestoresLifecycle()
    {
        var connection = await CreateWebConnectionAsync();
        var current = await WebServices.Find(item => item.Id == connection.DestinationResourceId).SingleAsync();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.NotNull(
            await Services.GetRequiredService<FenceRegisteredResource>()(
                new FenceRegisteredResourceRequest(
                    TenantId: Data.TenantId,
                    ResourceTypeId: WebServiceResourceDeployment.ResourceType,
                    ResourceId: current.Id),
                session: session));
        await WebServices.ReplaceOneAsync(
            session,
            item => item.Id == current.Id,
            current.BeginDeletion(DateTime.UtcNow));

        var result = await Services.GetRequiredService<ReconcileConnectionsForResource>()(
            new ReconcileConnectionsForResourceRequest(
                TenantId: Data.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: current.Id),
            session: session);

        Assert.Equal(
            connection.Id,
            Assert.IsType<ResourceConnectionDestinationDeletingConflict>(result.Value).ConnectionId);
        await session.AbortTransactionAsync();
        var unchanged = await WebServices.Find(item => item.Id == current.Id).SingleAsync();
        Assert.IsType<ActiveWebServiceLifecycle>(unchanged.Lifecycle);
        Assert.Equal(current.Revision, unchanged.Revision);
        Assert.Equal(connection.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
    }

    // Such a deployment must not get the address before the connection opens access for it.
    [Fact]
    public async Task Logical_connection_fields_are_refused_to_a_deployment_that_is_not_the_source_of_the_connection()
    {
        var connection = await CreateWebConnectionAsync();
        var source = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == connection.SourceResourceId)
            .SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == source.Id,
            source with
            {
                ResolvedPlacement = source.ResolvedPlacement with { KubernetesNamespace = "moved-namespace" },
            });
        ResourceConnectionValueReference[] references = [new(connection.Id, "Host")];
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();

        var admitted = await Services.GetRequiredService<AdmitResourceConnectionReferences>()(
            new AdmitResourceConnectionReferencesRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                connection.SourceResourceId,
                references),
            session,
            default);
        await session.AbortTransactionAsync();
        var resolved = await Services.GetRequiredService<ResolveResourceConnectionReferences>()(
            new ResolveResourceConnectionReferencesRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                connection.SourceResourceId,
                source.Id,
                references),
            default);

        Assert.Equal(
            "DeploymentCoverageUnavailable",
            Assert.IsType<ResourceConnectionReferencesUnavailable>(admitted.Value).ReasonCode);
        Assert.Equal(
            "DeploymentCoverageUnavailable",
            Assert.IsType<ResourceConnectionReferencesUnavailable>(resolved.Value).ReasonCode);
    }

    [Fact]
    public async Task ChangedPlacement_RefreshesTheConnectionOnceAndRetiresTheOldPolicyLocation()
    {
        var connection = await CreateWebConnectionAsync();
        var original = Assert.IsType<ActiveResourceConnection>(connection.Lifecycle).Target.Snapshot;
        var destination = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == connection.DestinationResourceId)
            .SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == destination.Id,
            destination with
            {
                ResolvedPlacement = destination.ResolvedPlacement with
                {
                    RuntimeCellId = ObjectId.GenerateNewId().ToString(),
                    KubernetesNamespace = "moved-namespace",
                },
            });

        Assert.Equal(1, await ReconcileAsync(connection.DestinationResourceId));
        var refreshed = await LoadConnectionAsync(connection.Id);
        // The generation is the ETag of the connection, so an unchanged topology must not raise it.
        Assert.Equal(0, await ReconcileAsync(connection.DestinationResourceId));
        Assert.Equal(0, await ReconcileAsync(connection.SourceResourceId));

        Assert.Equal(connection.Generation + 1, refreshed.Generation);
        Assert.Equal(refreshed.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
        var active = Assert.IsType<ActiveResourceConnection>(refreshed.Lifecycle);
        Assert.Equal("moved-namespace", active.Target.Snapshot.DestinationNamespace);
        Assert.Equal(original.Source, active.Target.Snapshot.Source);
        Assert.IsType<PendingConnectionApply>(active.Target.Status);
        var retired = Assert.Single(active.RetiringTargets);
        Assert.Equal(original, retired.Snapshot);
        Assert.IsType<PendingConnectionCleanup>(retired.Status);
        Assert.Equal(
            1,
            await DbContext.CountOutboxMessagesAsync(
                Data.TenantId,
                "pole.resource-connections/v1/resource-connection-reconciliation-requested"));
    }

    [Fact]
    public async Task RemovalOfTheOnlySourcePlacement_IsRefusedWhileTheConnectionExists()
    {
        var connection = await CreateWebConnectionAsync();
        var source = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == connection.SourceResourceId)
            .SingleAsync();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();

        var removal = await Services.GetRequiredService<RequestExactResourceDeploymentDeletion>()(
            new ResourceDeploymentExactMutationRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                source.ResourceId,
                source.Id,
                source.Revision,
                new ComputeProfileReference(source.ResolvedPlacement.Compute.ComputeProfileId)),
            session);

        var error = Assert.IsType<ResourceDeploymentMutationError>(removal.Value);
        Assert.Equal(connection.Id, Assert.IsType<ResourceDeploymentConnectionConflict>(error.Value).ConnectionId);
        await session.AbortTransactionAsync();
        Assert.Equal(connection.Generation, (await LoadConnectionAsync(connection.Id)).Generation);
    }

    [Fact]
    public async Task EndpointRemoval_RejectsAndRollsBack_WhileSameEndpointPortChangeRefreshesPolicy()
    {
        var connection = await CreateWebConnectionAsync();
        var current = await WebServices.Find(item => item.Id == connection.DestinationResourceId).SingleAsync();
        var persist = Services.GetRequiredService<PersistUpdatedWebServiceOutcome>();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var removed = current.UpdateDesiredState(
            current.Spec with { Config = current.Spec.Config with { PortMappings = [] } },
            current.Tags);

        var rejected = await persist(session, current, removed, UpdatedEvent(removed));

        Assert.Equal(connection.Id, Assert.IsType<WebServiceConnectionConflict>(rejected.Value).ConnectionId);
        await session.AbortTransactionAsync();
        var unchanged = await WebServices.Find(item => item.Id == current.Id).SingleAsync();
        Assert.Equal(current.Revision, unchanged.Revision);
        Assert.Equal("http", Assert.Single(unchanged.Spec.Config.PortMappings).Name);
        Assert.Equal(
            0,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.web-services/v1/web-service-updated"));

        session.StartTransaction();
        var changed = current.UpdateDesiredState(
            current.Spec with
            {
                Config = current.Spec.Config with
                {
                    PortMappings = [new PortMapping(81, "9090", "TCP", "http")],
                },
            },
            current.Tags);
        var accepted = await persist(session, current, changed, UpdatedEvent(changed));
        Assert.IsType<WebServiceUpdateAccepted>(accepted.Value);
        await session.CommitTransactionAsync();

        var refreshed = await LoadConnectionAsync(connection.Id);
        Assert.Equal(connection.Generation + 1, refreshed.Generation);
        var target = Assert.IsType<ActiveResourceConnection>(refreshed.Lifecycle).Target;
        Assert.Equal(81, target.Snapshot.DestinationServicePort);
        Assert.Equal(9090, target.Snapshot.DestinationPort);
        Assert.IsType<PendingConnectionApply>(target.Status);
        Assert.Equal(
            1,
            await DbContext.CountOutboxMessagesAsync(
                Data.TenantId,
                "pole.resource-connections/v1/resource-connection-reconciliation-requested"));
        Assert.Equal(
            1,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.web-services/v1/web-service-updated"));
    }

    [Fact]
    public async Task WholeResourceDeletion_CascadesConnection_WithRetainedCleanupSnapshot()
    {
        var connection = await CreateWebConnectionAsync();
        var original = Assert.IsType<ActiveResourceConnection>(connection.Lifecycle).Target.Snapshot;

        await DeleteReceiverAsync(connection);
        var deleting = await LoadConnectionAsync(connection.Id);
        Assert.Equal(connection.Generation + 1, deleting.Generation);
        var cleanup = Assert.Single(Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle).Targets);
        Assert.Equal(original, cleanup.Snapshot);
        Assert.Equal(
            1,
            await DbContext.CountOutboxMessagesAsync(
                Data.TenantId,
                "pole.resource-connections/v1/resource-connection-deletion-requested"));
        Assert.All(
            await DbContext.ResourceDeployments
                .Find(item => item.ResourceId == connection.DestinationResourceId)
                .ToListAsync(),
            deployment => Assert.Equal(ResourceDeploymentOperation.Delete, deployment.DesiredOperation));
    }

    /// <summary>A user confirms the connections that the deletion removes.</summary>
    private async Task DeleteReceiverAsync(ResourceConnection connection)
    {
        var affected = await Services.GetRequiredService<LoadResourceDeletionConnections>()(
            new ResourceDeletionConnectionsRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                connection.DestinationResourceId),
            CancellationToken.None);
        (await Mediator.Send(Data.DeleteWebService("receiver", affected.Confirmation))).AssertSuccess();
    }

    private async Task<ResourceConnection> CreateWebConnectionAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        _ = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name, "caller").ToCommand())).AssertSuccess();
        _ = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name, "receiver").ToCommand())).AssertSuccess();
        return await Services.ConnectAsync(
            Data,
            "caller-to-receiver",
            new ResourceReference("WebService", "caller"),
            new ResourceReference("WebService", "receiver"),
            "http");
    }

    private Task<ResourceConnection> LoadConnectionAsync(string id) =>
        Connections.Find(item => item.Id == id).SingleAsync();

    /// <summary>Compares every connection of the resource with the current placements, as a changed placement does.</summary>
    private async Task<int> ReconcileAsync(string resourceId)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var outcome = await Services.GetRequiredService<ReconcileConnectionsForResource>()(
            new ReconcileConnectionsForResourceRequest(
                Data.TenantId,
                WebServiceResourceDeployment.ResourceType,
                resourceId),
            session);
        await session.CommitTransactionAsync();
        return Assert.IsType<ResourceConnectionTopologyValid>(outcome.Value).RefreshedCount;
    }

    private static WebServiceUpdatedEvent UpdatedEvent(WebService service)
    {
        var spec = service.Spec;

        static WebServiceProbeConfigSnapshot Probe(ProbeConfig probe) => new(
            probe.Path,
            probe.Port,
            probe.InitialDelaySeconds,
            probe.PeriodSeconds,
            probe.TimeoutSeconds,
            probe.FailureThreshold,
            probe.SuccessThreshold);

        return new WebServiceUpdatedEvent(
            service.Id,
            service.Name,
            service.ResourceGroupId,
            service.IsolationScopeId,
            service.Revision,
            WebServiceLifecycleState.Active,
            new WebServiceSpecSnapshot(
                new WebServiceImageInfoSnapshot(
                    spec.Image.ResolvedImage!.Server,
                    spec.Image.ResolvedImage!.Name,
                    spec.Image.ResolvedImage!.Tag,
                    spec.Image.ResolvedImage!.SecretName),
                new WebServiceConfigSnapshot(
                    spec.Config.EnvironmentVariables,
                    spec.Config
                        .PortMappings
                        .Select(mapping => new PortMappingSnapshot(
                            mapping.ServicePort,
                            mapping.TargetPort,
                            mapping.Protocol,
                            mapping.Name))
                        .ToImmutableList()),
                spec.Autoscaling is null
                    ? null
                    : new AutoscalingSpecSnapshot(
                        spec.Autoscaling.MinReplicas,
                        spec.Autoscaling.MaxReplicas,
                        new AutoscalingMetricSnapshot(
                            spec.Autoscaling.Metric.Type,
                            spec.Autoscaling.Metric.TargetAverageUtilization)),
                new WebServiceProbeSpecSnapshot(
                    Probe(spec.Probes.Startup),
                    Probe(spec.Probes.Liveness),
                    Probe(spec.Probes.Readiness))),
            new WebServiceExposureSnapshot(
                service.Exposure.Mode.ToString(),
                service.Exposure.GeneratedHostnameLabelPrefix),
            service.Tags,
            new WebServiceDesiredDeploymentSnapshot("deployment", "target", service.ActiveRevision, 1, []))
        {
            EventCore = EventCore.Create(service.TenantId),
        };
    }
}
