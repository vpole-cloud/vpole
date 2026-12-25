// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests.Integration;

[Collection(nameof(WebServicesMongoCollection))]
public sealed class WebServiceDeploymentConsumerTests(
    WebServicesMongoFixture fixture
) : IAsyncLifetime
{
    private const string CompletionEventType = "pole.web-services/v1/web-service-deployment-completed";

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Handle_MarksReleaseSucceeded_WhenDeploymentApplySucceeds()
    {
        var release = await InsertPendingReleaseAsync();
        var consumer = fixture.CreateDeploymentConsumer();

        await consumer.Handle(CreateDeploymentEvent(release));

        var saved = await fixture.Releases.Find(r => r.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Succeeded, saved.Outcome);
        Assert.NotNull(saved.CompletedAtUtc);
        Assert.Null(saved.FailureMessage);
    }

    [Fact]
    public async Task Handle_LeavesReleasePending_WhenAppliedGenerationDoesNotMatch()
    {
        var release = await InsertPendingReleaseAsync();
        var consumer = fixture.CreateDeploymentConsumer();
        var applied = CreateDeploymentEvent(release) with
        {
            Generation = release.Deployment.DeploymentGeneration + 1,
        };

        await consumer.Handle(applied);

        var saved = await fixture.Releases.Find(r => r.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Pending, saved.Outcome);
        Assert.Null(saved.CompletedAtUtc);
        Assert.Equal(
            0L,
            await fixture.OutboxMessages.CountDocumentsAsync(message => message.EventType == CompletionEventType));
    }

    [Fact]
    public async Task Handle_DoesNotPublishAnotherCompletion_WhenDeliveryIsRepeated()
    {
        var release = await InsertPendingReleaseAsync();
        var consumer = fixture.CreateDeploymentConsumer();
        var deployment = CreateDeploymentEvent(release);

        await consumer.Handle(deployment);
        await consumer.Handle(deployment);

        var completionEvents = await fixture.OutboxMessages
            .Find(message => message.EventType == CompletionEventType)
            .ToListAsync();
        Assert.Single(completionEvents);
    }

    [Fact]
    public async Task Handle_MarksReleaseFailed_WhenDeploymentFailureIsTerminal()
    {
        var release = await InsertPendingReleaseAsync();
        var consumer = fixture.CreateDeploymentConsumer();

        await consumer.Handle(CreateFailureEvent(release, retryable: false));

        var saved = await fixture.Releases.Find(item => item.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Failed, saved.Outcome);
        Assert.NotNull(saved.CompletedAtUtc);
        Assert.Contains("ManifestInvalid", saved.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(
            1L,
            await fixture.OutboxMessages.CountDocumentsAsync(message => message.EventType == CompletionEventType));
    }

    [Fact]
    public async Task Handle_LeavesReleasePending_WhenDeploymentFailureIsRetryable()
    {
        var release = await InsertPendingReleaseAsync();
        var consumer = fixture.CreateDeploymentConsumer();

        await consumer.Handle(CreateFailureEvent(release, retryable: true));

        var saved = await fixture.Releases.Find(item => item.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Pending, saved.Outcome);
        Assert.Null(saved.CompletedAtUtc);
        Assert.Equal(
            0L,
            await fixture.OutboxMessages.CountDocumentsAsync(message => message.EventType == CompletionEventType));
    }

    private async Task<WebServiceRelease> InsertPendingReleaseAsync()
    {
        var release = WebServiceTestData.PendingRelease();
        await fixture.Releases.InsertOneAsync(release);
        return release;
    }

    private static ResourceDeploymentAppliedEvent CreateDeploymentEvent(WebServiceRelease release) => new(
        release.Deployment.ResourceDeploymentId,
        WebServiceResourceDeployment.ResourceType.Value,
        release.WebServiceId,
        "507f1f77bcf86cd799439052",
        release.Deployment.DeploymentGeneration,
        release.Deployment.ResourceRevision)
    {
        EventCore = EventCore.Create(release.TenantId),
    };

    private static ResourceDeploymentFailedEvent CreateFailureEvent(WebServiceRelease release, bool retryable) => new(
        release.Deployment.ResourceDeploymentId,
        WebServiceResourceDeployment.ResourceType.Value,
        release.WebServiceId,
        "507f1f77bcf86cd799439052",
        release.Deployment.DeploymentGeneration,
        "Apply",
        "ManifestInvalid",
        retryable,
        release.Deployment.ResourceRevision)
    {
        EventCore = EventCore.Create(release.TenantId),
    };
}
