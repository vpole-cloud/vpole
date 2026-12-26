// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Domains.Application.Endpoints;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Hostnames;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>
///     The reconciler advances a deployment's revision on its own. A request must not fail because that happened
///     between the handler's read and its transaction.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceDeploymentRevisionRaceTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const int MaxAttempts = 3;
    private const string Updated = "pole.web-services/v1/web-service-updated";
    private int _reads;
    private int? _advanceTimes;

    /// <summary>Lets a request through the Mediator see a revision that advances after its read.</summary>
    protected override void ConfigureServices(IServiceCollection services)
    {
        var registered = services.Last(item => item.ServiceType == typeof(LoadResourceDeploymentSet));
        services.Add(
            new ServiceDescriptor(
                typeof(LoadResourceDeploymentSet),
                provider =>
                {
                    var load = (LoadResourceDeploymentSet)registered.ImplementationFactory!(provider);
                    LoadResourceDeploymentSet advancing = async (request, ct) =>
                    {
                        var snapshot = await load(request, ct);
                        if (_advanceTimes is { } times)
                            await AdvanceRevisionAsync(request.ResourceId, times, ct);
                        return snapshot;
                    };
                    return advancing;
                },
                registered.Lifetime));
    }

    /// <summary>A command that names its service reads the authorized ID of the actor of the scope.</summary>
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
    }

    [Fact]
    public async Task Delete_service_accepts_a_revision_advanced_after_its_read()
    {
        var (service, _) = await CreatePublicServiceAsync();
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceHandler>(
            Services,
            AdvanceAfterSetRead(times: 1));

        var result = await handler.HandleAsync(new DeleteWebServiceRequest(service.Id, Data.TenantId, Data.User));

        Assert.IsType<DeleteWebServiceResponse>(result.Value);
        Assert.Equal(2, _reads);
        Assert.IsType<DeletingWebServiceLifecycle>((await LoadServiceAsync(service.Id)).Lifecycle);
        Assert.Equal(ResourceDeploymentOperation.Delete, (await LoadDeploymentAsync(service.Id)).DesiredOperation);
    }

    [Fact]
    public async Task Delete_service_reports_the_conflict_without_writes_after_its_last_attempt()
    {
        var (service, _) = await CreatePublicServiceAsync();
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceHandler>(
            Services,
            AdvanceAfterSetRead(times: int.MaxValue));

        var result = await handler.HandleAsync(new DeleteWebServiceRequest(service.Id, Data.TenantId, Data.User));

        var error = Assert.IsType<DeleteWebServiceError>(result.Value);
        AssertDeploymentChanged(error.Value);
        Assert.Equal(MaxAttempts, _reads);
        Assert.IsType<ActiveWebServiceLifecycle>((await LoadServiceAsync(service.Id)).Lifecycle);
        Assert.Equal(ResourceDeploymentOperation.Apply, (await LoadDeploymentAsync(service.Id)).DesiredOperation);
    }

    [Fact]
    public async Task Hostname_add_and_delete_accept_a_revision_advanced_after_their_read()
    {
        var (service, deployment) = await CreatePublicServiceAsync();
        var zone = await CreateZoneAsync(deployment.DeploymentTargetId);
        _advanceTimes = 1;

        var added = (await Mediator.Send(AddRequest(service.Name, zone))).AssertHandlerOutcome();

        Assert.Equal(2, Assert.IsType<PlacementSummaryDto>(added.Value).Ingress!.Hostnames.Count());
        Assert.Equal(2, _reads);
        var custom = Assert.Single(await LoadCustomBindingsAsync(service.Id));

        _reads = 0;
        var removed = (await Mediator.Send(
                new DeleteWebServiceHostnameRequest(service.Name, custom.Id, Data.TenantId, Data.User)))
            .AssertHandlerOutcome();

        Assert.Single(Assert.IsType<PlacementSummaryDto>(removed.Value).Ingress!.Hostnames);
        Assert.Equal(2, _reads);
        Assert.Empty(await LoadCustomBindingsAsync(service.Id));
    }

    [Fact]
    public async Task Hostname_add_reports_the_conflict_without_a_binding_after_its_last_attempt()
    {
        var (service, deployment) = await CreatePublicServiceAsync();
        var zone = await CreateZoneAsync(deployment.DeploymentTargetId);
        _advanceTimes = int.MaxValue;

        var result = (await Mediator.Send(AddRequest(service.Name, zone))).AssertHandlerOutcome();

        var error = Assert.IsType<WebServiceHostnameError>(result.Value);
        AssertDeploymentChanged(error.Value);
        Assert.Equal(MaxAttempts, _reads);
        Assert.Empty(await LoadCustomBindingsAsync(service.Id));
        Assert.Equal(service.ActiveRevision, (await LoadServiceAsync(service.Id)).ActiveRevision);
    }

    [Theory]
    [InlineData("update", typeof(UpdateWebServiceResponse))]
    [InlineData("update-expected-revision", typeof(UpdateWebServiceResponse))]
    [InlineData("image-tag", typeof(UpdateWebServiceImageTagResponse))]
    [InlineData("scale", typeof(UpdateWebServiceResponse))]
    public async Task Update_accepts_a_revision_advanced_after_its_read(string operation, Type accepted)
    {
        var (service, _) = await CreatePublicServiceAsync();
        var before = await ReadWritesAsync(service.Id);

        var result = await UpdateAsync(operation, service, AdvanceAfterSetRead(times: 1));

        Assert.IsType(accepted, result);
        Assert.Equal(2, _reads);
        Assert.Equal(
            new Writes(before.Revision + 1, before.Events + 1, before.AuditRecords + 1, before.Releases + 1),
            await ReadWritesAsync(service.Id));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("update-expected-revision")]
    [InlineData("image-tag")]
    [InlineData("scale")]
    public async Task Update_reports_the_conflict_without_writes_after_its_last_attempt(string operation)
    {
        var (service, _) = await CreatePublicServiceAsync();
        var before = await ReadWritesAsync(service.Id);

        var result = await UpdateAsync(operation, service, AdvanceAfterSetRead(times: int.MaxValue));

        AssertDeploymentChanged(ErrorOf(result));
        Assert.Equal(MaxAttempts, _reads);
        Assert.Equal(before, await ReadWritesAsync(service.Id));
    }

    [Fact]
    public async Task Update_with_an_expected_revision_still_rejects_a_change_of_the_service()
    {
        var (service, _) = await CreatePublicServiceAsync();
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        LoadResourceDeploymentSet scaleAfterRead = async (request, ct) =>
        {
            var snapshot = await load(request, ct);
            if (++_reads == 1)
                (await Mediator.Send(ScaleRequest(service), ct)).AssertSuccess();
            return snapshot;
        };

        var result = await UpdateAsync("update-expected-revision", service, scaleAfterRead);

        Assert.IsType<WebServiceUpdateConflict>(ErrorOf(result));
        var stored = await LoadServiceAsync(service.Id);
        Assert.Equal(service.ActiveRevision + 1, stored.ActiveRevision);
        Assert.DoesNotContain("MODE", stored.Spec.Config.EnvironmentVariables.Keys);
    }

    private async Task<object?> UpdateAsync(
        string operation,
        WebService service,
        LoadResourceDeploymentSet load)
    {
        switch (operation)
        {
            case "image-tag":
                var issued = WebServiceDeploymentTokenFactory.Issue(
                    service.TenantId,
                    service.Id,
                    "race-test",
                    Data.UserId,
                    Data.UserEmail,
                    WebServiceDeploymentTokenFactory.DefaultOptions);
                await Fixture.Database.WebServiceDeploymentTokens().InsertOneAsync(issued.Token);
                return (await ActivatorUtilities
                    .CreateInstance<UpdateWebServiceImageTagHandler>(Services, new TenantContextAccessor(), load)
                    .HandleAsync(
                        new UpdateWebServiceImageTagRequest(
                            service.Id,
                            new UpdateWebServiceImageTagRequestBody("1.28", "test"),
                            Authorization: $"Bearer {issued.RawToken}"))).Value;
            case "scale":
                return (await ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(Services, load)
                    .HandleAsync(ScaleRequest(service))).Value;
            default:
                var spec = service.Spec.ToDto();
                spec = spec with
                {
                    Config = spec.Config with
                    {
                        EnvironmentVariables = spec.Config.EnvironmentVariables.SetItem("MODE", "changed"),
                    },
                };
                return (await ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(Services, load)
                    .HandleAsync(
                        new UpdateWebServiceRequest(
                            service.Id,
                            new UpdateWebServiceRequestBody(
                                spec,
                                service.Tags.ToImmutableHashSet(),
                                service.Exposure.Mode,
                                Replicas: 2,
                                ExpectedRevision: operation == "update-expected-revision"
                                    ? service.ActiveRevision
                                    : null),
                            Data.TenantId,
                            Data.User))).Value;
        }
    }

    private UpdateWebServiceRequest ScaleRequest(WebService service) => new(
        service.Id,
        new UpdateWebServiceRequestBody(
            service.Spec.ToDto(),
            service.Tags.ToImmutableHashSet(),
            service.Exposure.Mode,
            Replicas: 3),
        Data.TenantId,
        Data.User);

    private static object? ErrorOf(object? result) => result switch
    {
        UpdateWebServiceError error => error.Value,
        UpdateWebServiceImageTagError error => error.Value,
        _ => result,
    };

    private async Task<Writes> ReadWritesAsync(string serviceId) => new(
        (await LoadServiceAsync(serviceId)).ActiveRevision,
        await DbContext.CountOutboxMessagesAsync(Data.TenantId, Updated),
        (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId)).Count,
        await Fixture.Database.WebServiceReleases().CountDocumentsAsync(item => item.WebServiceId == serviceId));

    private sealed record Writes(
        long Revision,
        long Events,
        int AuditRecords,
        long Releases
    );

    private static void AssertDeploymentChanged(object? error) =>
        Assert.IsType<ResourceDeploymentChanged>(Assert.IsType<ResourceDeploymentMutationError>(error).Value);

    private LoadResourceDeploymentSet AdvanceAfterSetRead(int times)
    {
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        return async (request, ct) =>
        {
            var snapshot = await load(request, ct);
            await AdvanceRevisionAsync(request.ResourceId, times, ct);
            return snapshot;
        };
    }

    private async Task AdvanceRevisionAsync(
        string serviceId,
        int times,
        CancellationToken ct)
    {
        if (++_reads > times)
            return;
        var write = await DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.TenantId == Data.TenantId && item.ResourceId == serviceId,
            Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1),
            cancellationToken: ct);
        Assert.Equal(1, write.ModifiedCount);
    }

    private async Task<(WebService Service, PlacementSummaryDto Deployment)> CreatePublicServiceAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Public },
            })).AssertSuccess();
        return (await LoadServiceAsync(created.WebServiceId), created.Placement);
    }

    private async Task<string> CreateZoneAsync(string deploymentTargetId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var outcome = await Mediator.Send(
            new CreateDomainZoneRequest(
                new CreateDomainZoneBody(deploymentTargetId, $"zone-{suffix}", $"zone-{suffix}"),
                Data.TenantId,
                Data.User));
        return Assert.IsType<TenantDomainZoneSnapshot>(outcome.AssertHandlerOutcome().Value).Id;
    }

    private AddWebServiceHostnameRequest AddRequest(string serviceName, string zoneId) => new(
        serviceName,
        new AddWebServiceHostnameBody(zoneId, "api", "api-hostname"),
        Data.TenantId,
        Data.User);

    private Task<WebService> LoadServiceAsync(string id) =>
        Fixture.Database.WebServices().Find(item => item.Id == id).SingleAsync();

    private Task<ResourceDeployment> LoadDeploymentAsync(string serviceId) => DbContext.ResourceDeployments
        .Find(item => item.ResourceId == serviceId)
        .SingleAsync();

    private async Task<HostnameBinding[]> LoadCustomBindingsAsync(string serviceId)
    {
        var bindings = await Fixture.Database
            .GetCollection<HostnameBinding>("HostnameBindings")
            .Find(item => item.ResourceId == serviceId)
            .ToListAsync();
        return bindings.Where(item => item.Kind == HostnameBindingKind.Custom).ToArray();
    }
}
