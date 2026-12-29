// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Testing;
using Xunit;

namespace Pole.Features.WebServices.Tests.Integration;

[Collection(nameof(WebServicesMongoCollection))]
public sealed class WebServiceMutationTests(
    WebServicesMongoFixture fixture
) : IAsyncLifetime
{
    private TestResourceGroup _group = null!;
    private CreateWebServicePlatform _platform = null!;
    private IServiceScope _scope = null!;
    private ServiceProvider _services = null!;
    private IMediator Mediator => _scope.ServiceProvider.GetRequiredService<IMediator>();

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        _group = await new ResourceGroupTestData(fixture.Database).CreateAsync(TestPlatformDefaults.TenantId);
        _platform = new CreateWebServicePlatform(_group);
        _services = WebServicesTestHost.Create(fixture, _platform);
        _scope = _services.CreateScope();
    }

    public Task DisposeAsync()
    {
        _scope.Dispose();
        _services.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Rollback_RestoresSucceededReleaseSpec()
    {
        var group = _group;
        var template = CreateRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();
        await fixture.Releases.UpdateOneAsync(
            release => release.WebServiceId == created.WebServiceId && release.ResourceRevision == 1,
            Builders<WebServiceRelease>.Update
                .Set(release => release.Outcome, WebServiceReleaseOutcome.Succeeded)
                .Set(release => release.CompletedAtUtc, DateTime.UtcNow));
        var updatedSpec = WebServiceTestData.Spec() with
        {
            Image = new ImageInfoDto("docker.io", "nginx", "1.28"),
        };
        await ChangeAsync(created.WebServiceId, updatedSpec, WebServiceExposureMode.Public);

        var rollback = (await Mediator.Send(
            new RollbackWebServiceRequest(
                "web-api",
                new RollbackWebServiceRequestBody(1, 2),
                TestPlatformDefaults.TenantId,
                WebServiceTestData.User))).AssertSuccess();

        Assert.Equal(3, rollback.ResourceRevision);
        var saved = await fixture.WebServices.Find(service => service.Id == created.WebServiceId).SingleAsync();
        Assert.Equal("1.27", saved.Spec.Image.ResolvedImage!.Tag);
        Assert.Equal(WebServiceExposureMode.Public, saved.Exposure.Mode);
        var release = await fixture.Releases.Find(item => item.Id == rollback.ReleaseId).SingleAsync();
        Assert.Equal(WebServiceReleaseAction.Rollback, release.Action);
        Assert.Equal("1.27", release.Spec.Image.ResolvedImage!.Tag);
    }

    [Fact]
    public async Task Rollback_PublicRejectsHistoricalUdpSpecWithoutMutation()
    {
        var group = _group;
        var template = CreateRequest(group.Id);
        var privateSpec = WebServiceTestData.Spec() with
        {
            Config = WebServiceTestData.Spec().Config with
            {
                PortMappings = [new PortMappingDto(80, "http", "UDP", "datagram")],
            },
        };
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with
                {
                    Exposure = WebServiceExposureMode.Private,
                    Spec = privateSpec,
                },
            })).AssertSuccess();
        await fixture.Releases.UpdateOneAsync(
            release => release.WebServiceId == created.WebServiceId && release.ResourceRevision == 1,
            Builders<WebServiceRelease>.Update
                .Set(release => release.Outcome, WebServiceReleaseOutcome.Succeeded)
                .Set(release => release.CompletedAtUtc, DateTime.UtcNow));
        await ChangeAsync(created.WebServiceId, WebServiceTestData.Spec(), WebServiceExposureMode.Public);

        var beforeService = await fixture.WebServices.Find(service => service.Id == created.WebServiceId).SingleAsync();
        var beforeApplyCount = _platform.ApplyRequests.Count;
        var beforeReleaseCount
            = await fixture.Releases.CountDocumentsAsync(release => release.WebServiceId == created.WebServiceId);
        var beforeUpdatedEvents = await CountEventsAsync("pole.web-services/v1/web-service-updated");

        var result = await Mediator.Send(
            new RollbackWebServiceRequest(
                "web-api",
                new RollbackWebServiceRequestBody(1, 2),
                TestPlatformDefaults.TenantId,
                WebServiceTestData.User));

        var incompatible = Assert.IsType<RollbackWebServicePublicSpecIncompatible>(
            Assert.IsType<RollbackWebServiceOutcome>(result.Value).Value);
        Assert.Equal(created.WebServiceId, incompatible.WebServiceId);
        Assert.Equal(1, incompatible.TargetRevision);
        var afterService = await fixture.WebServices.Find(service => service.Id == created.WebServiceId).SingleAsync();
        Assert.Equal(beforeService.ActiveRevision, afterService.ActiveRevision);
        Assert.Equal(beforeService.Revision, afterService.Revision);
        Assert.Equal(beforeApplyCount, _platform.ApplyRequests.Count);
        Assert.Equal(
            beforeReleaseCount,
            await fixture.Releases.CountDocumentsAsync(release => release.WebServiceId == created.WebServiceId));
        Assert.Equal(beforeUpdatedEvents, await CountEventsAsync("pole.web-services/v1/web-service-updated"));
    }

    [Fact]
    public async Task Rollback_PrivateAllowsHistoricalUdpSpec()
    {
        var group = _group;
        var template = CreateRequest(group.Id);
        var privateSpec = WebServiceTestData.Spec() with
        {
            Config = WebServiceTestData.Spec().Config with
            {
                PortMappings = [new PortMappingDto(80, "http", "UDP", "datagram")],
            },
        };
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with
                {
                    Exposure = WebServiceExposureMode.Private,
                    Spec = privateSpec,
                },
            })).AssertSuccess();
        await fixture.Releases.UpdateOneAsync(
            release => release.WebServiceId == created.WebServiceId && release.ResourceRevision == 1,
            Builders<WebServiceRelease>.Update
                .Set(release => release.Outcome, WebServiceReleaseOutcome.Succeeded)
                .Set(release => release.CompletedAtUtc, DateTime.UtcNow));
        await ChangeAsync(created.WebServiceId, WebServiceTestData.Spec(), WebServiceExposureMode.Private);

        var rollback = (await Mediator.Send(
            new RollbackWebServiceRequest(
                "web-api",
                new RollbackWebServiceRequestBody(1, 2),
                TestPlatformDefaults.TenantId,
                WebServiceTestData.User))).AssertSuccess();

        var service = await fixture.WebServices.Find(item => item.Id == created.WebServiceId).SingleAsync();
        Assert.Equal(WebServiceExposureMode.Private, service.Exposure.Mode);
        Assert.Equal("UDP", service.Spec.Config.PortMappings.Single().Protocol);
        Assert.Equal(3, rollback.ResourceRevision);
    }

    [Fact]
    public async Task Rollback_DoesNotReadSucceededReleaseFromAnotherTenant()
    {
        const string otherTenantId = "507f1f77bcf86cd799439022";
        var group = _group;
        var created = (await Mediator.Send(CreateRequest(group.Id))).AssertSuccess();
        var placement = created.Placement;
        var foreign = WebServiceReleaseFactory.CreatePending(
                otherTenantId,
                created.WebServiceId,
                7,
                WebServiceReleaseAction.Update,
                null,
                null,
                WebServiceTestData.Spec().ToDomain(),
                new WebServiceReleaseDeployment(
                    placement.DeploymentId,
                    placement.DeploymentTargetId,
                    7,
                    placement.DesiredGeneration,
                    WebServiceReleaseDeploymentOutcome.Succeeded,
                    DateTime.UtcNow,
                    null,
                    null),
                null,
                null,
                new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow),
                WebServiceExposure.Create(WebServiceExposureMode.Public)) with
            {
                Outcome = WebServiceReleaseOutcome.Succeeded,
                CompletedAtUtc = DateTime.UtcNow,
            };
        await fixture.Releases.InsertOneAsync(foreign);

        var rollback = await Mediator.Send(
            new RollbackWebServiceRequest(
                "web-api",
                new RollbackWebServiceRequestBody(7, 1),
                TestPlatformDefaults.TenantId,
                WebServiceTestData.User));
        var rollbackError = rollback.AssertFailure();
        var rollbackState = Assert.IsType<RollbackWebServiceStateError>(rollbackError.Value);
        Assert.IsType<WebServiceReleaseNotFound>(rollbackState.Value);
        _scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            otherTenantId,
            "Other tenant",
            TenantRole.Member,
            ResourceGroupRoles.None);
        var history = await Mediator.Send(
            new GetWebServiceReleasesRequest
            {
                Id = created.WebServiceId,
                TenantId = otherTenantId,
            });
        // The pipeline locates the service in the caller's read scope, so another tenant's caller gets the 404
        // before the handler runs.
        var rejected = Assert.IsType<PipelineRejected>(history.Value);
        var notFound = Assert.IsType<TenantResourceNotFound>(rejected.Reason);
        Assert.Equal("web-services.not-found", notFound.Problem.Code);
        Assert.Equal(created.WebServiceId, notFound.ResourceId);
    }

    /// <summary>Stores the next configuration of the service, which a rollback leaves again.</summary>
    private async Task ChangeAsync(
        string id,
        WebServiceSpecDto spec,
        WebServiceExposureMode exposure)
    {
        var current = await fixture.WebServices.Find(item => item.Id == id).SingleAsync();
        var changed = current.ActivatePrepared(
            spec.ToDomain(),
            current.Tags,
            current.Exposure with { Mode = exposure });
        Assert.Equal(current.ActiveRevision + 1, changed.ActiveRevision);
        await fixture.WebServices.ReplaceOneAsync(item => item.Id == id, changed);
    }

    private static CreateWebServiceRequest CreateRequest(string groupId)
    {
        var request = WebServiceTestData.Create(groupId);
        return request with { Body = request.Body with { Exposure = WebServiceExposureMode.Public } };
    }

    private Task<long> CountEventsAsync(string eventType) =>
        fixture.OutboxMessages.CountDocumentsAsync(message => message.EventType == eventType);
}
