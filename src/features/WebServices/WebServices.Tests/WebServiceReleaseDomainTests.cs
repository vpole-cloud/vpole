// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceReleaseDomainTests
{
    [Fact]
    public void DesiredState_NoOpKeepsRevision_AndPlacementOnlyAdvanceIncrementsItOnce()
    {
        var service = CreateService();

        var unchanged = service.UpdateDesiredState(service.Spec, ["production"]);
        var placementChanged = unchanged.AdvancePlacementDesiredState();

        Assert.Same(service, unchanged);
        Assert.Equal(service.ActiveRevision + 1, placementChanged.ActiveRevision);
        Assert.Equal(service.Revision + 1, placementChanged.Revision);
    }

    [Theory]
    [InlineData(true, WebServiceReleaseOutcome.Succeeded, WebServiceReleaseDeploymentOutcome.Succeeded)]
    [InlineData(false, WebServiceReleaseOutcome.Failed, WebServiceReleaseDeploymentOutcome.Failed)]
    public void ReleaseCompletion_GivesTheReleaseTheResultOfItsDeployment(
        bool succeeded,
        WebServiceReleaseOutcome outcome,
        WebServiceReleaseDeploymentOutcome deploymentOutcome)
    {
        var completed = Complete(PendingRelease(), succeeded);

        Assert.Equal(outcome, completed.Outcome);
        Assert.Equal(deploymentOutcome, completed.Deployment.Outcome);
        Assert.NotNull(completed.CompletedAtUtc);
        Assert.Equal(completed.CompletedAtUtc, completed.Deployment.CompletedAtUtc);
        Assert.Equal(succeeded ? null : "ApplyFailed", completed.Deployment.FailureCode);
        Assert.Equal(succeeded ? null : "cluster unavailable", completed.FailureMessage);
    }

    [Fact]
    public void ReleaseCompletion_IgnoresAnotherDeploymentRevisionOrGeneration()
    {
        var release = PendingRelease();

        Assert.Same(release, Complete(release, succeeded: true, deploymentId: "507f1f77bcf86cd799439102"));
        Assert.Same(release, Complete(release, succeeded: true, revision: Revision - 1));
        Assert.Same(release, Complete(release, succeeded: true, generation: Generation - 1));
    }

    [Fact]
    public void ReleaseCompletion_KeepsTheFirstResultAndASupersededRelease()
    {
        var failed = Complete(PendingRelease(), succeeded: false);
        var superseded = PendingRelease() with { Outcome = WebServiceReleaseOutcome.Superseded };

        Assert.Same(failed, Complete(failed, succeeded: true));
        Assert.Same(superseded, Complete(superseded, succeeded: true));
    }

    private const string DeploymentId = "507f1f77bcf86cd799439101";
    private const long Revision = 4;
    private const long Generation = 6;

    private static WebServiceRelease Complete(
        WebServiceRelease release,
        bool succeeded,
        string deploymentId = DeploymentId,
        long revision = Revision,
        long generation = Generation) => WebServiceReleaseFactory.ApplyCompletion(
        release,
        deploymentId,
        revision,
        generation,
        succeeded,
        succeeded ? null : "ApplyFailed",
        succeeded ? null : "cluster unavailable",
        DateTime.UtcNow);

    private static WebServiceRelease PendingRelease() => WebServiceReleaseFactory.CreatePending(
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        Revision,
        WebServiceReleaseAction.Update,
        null,
        null,
        CreateService().Spec,
        new WebServiceReleaseDeployment(
            DeploymentId,
            "507f1f77bcf86cd799439201",
            Revision,
            Generation,
            WebServiceReleaseDeploymentOutcome.Pending,
            null,
            null,
            null),
        null,
        null,
        new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow),
        CreateService().Exposure);

    private static WebService CreateService()
    {
        var probe = WebServiceTestData.HttpCheck("/health", "8080");
        return WebServiceFactory.Create(
            "api",
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            new WebServiceSpec(
                new ImageInfo("registry.example.test", "team/api", "latest", SecretName: null),
                new WebServiceConfig
                {
                    EnvironmentVariables = ImmutableDictionary<string, string>.Empty,
                    PortMappings = ImmutableList<PortMapping>.Empty,
                    ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
                    SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
                },
                null,
                new ProbeSpec(probe, probe, probe),
                InternetAccess: false,
                Metrics: null,
                Command: null,
                Args: null,
                UserId: null),
            WebServiceExposure.Create(WebServiceExposureMode.Public),
            WebServiceFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                Tags = ImmutableHashSet.Create("production"),
            });
    }
}
