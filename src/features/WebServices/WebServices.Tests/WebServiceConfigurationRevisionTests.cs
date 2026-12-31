// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceConfigurationRevisionTests
{
    private const string BuildConfigurationId = "6b800088b213917a38c38011";
    private static readonly ImageInfo Direct = new("registry.example", "application", "v1", SecretName: null);

    /// <summary>Each of these replaces something that an open form holds.</summary>
    [Fact]
    public void A_changed_configuration_moves_the_revision_once()
    {
        var service = Service(Direct, new ActiveWebServiceLifecycle());

        AssertMoved(service, service.UpdateDesiredState(service.Spec with { InternetAccess = true }, service.Tags));
        AssertMoved(service, service.UpdateDesiredState(service.Spec, ["production"]));
        AssertMoved(
            service,
            service.UpdateDesiredState(
                service.Spec,
                service.Tags,
                WebServiceExposure.Create(WebServiceExposureMode.Public)));
        AssertMoved(service, service.ChangePlacementConfiguration());
        AssertMoved(service, service.UpdateImageTag("v2"));
        AssertMoved(service, service.Rollback(service.Spec with { Image = Direct with { Tag = "v0" } }));

        var prepared = Service(Direct, new PreparedWebServiceLifecycle());
        AssertMoved(prepared, prepared.ActivatePrepared(prepared.Spec, [], prepared.Exposure));
        var unbound = Service(new UnboundSourceBuildImage(), new PreparedWebServiceLifecycle());
        AssertMoved(
            unbound,
            unbound.AcceptConfigurationAwaitingArtifact(
                unbound.Spec with { Image = WebServiceImageFactory.Pending(BuildConfigurationId) },
                [],
                unbound.Exposure));
    }

    [Fact]
    public void A_new_release_of_the_same_configuration_keeps_the_revision()
    {
        var service = Service(Direct, new ActiveWebServiceLifecycle());

        AssertKept(service, service.Redeploy());
        AssertKept(service, service.AdvancePlacementDesiredState());
        AssertKept(service, service.UpdateImageTag(Direct.Tag));
        AssertKept(service, service.Rollback(service.Spec));
        // A rollback keeps the present internet access, so a release that differs only there changes nothing.
        AssertKept(service, service.Rollback(service.Spec with { InternetAccess = true }));

        var awaiting = Service(
            WebServiceImageFactory.Pending(BuildConfigurationId),
            new AwaitingFirstArtifactWebServiceLifecycle());
        AssertKept(
            awaiting,
            awaiting.PromoteArtifact(
                DeliveredSourceBuildImage.Create(
                    BuildConfigurationId,
                    Direct,
                    "sha256:" + new string('a', 64),
                    "6b800088b213917a38c38012",
                    1)));
    }

    [Fact]
    public void Equal_values_and_a_deletion_keep_the_revision()
    {
        var service = Service(Direct, new ActiveWebServiceLifecycle());

        Assert.Same(service, service.UpdateDesiredState(service.Spec, service.Tags));
        Assert.Equal(service.ConfigurationRevision, service.BeginDeletion(DateTime.UtcNow).ConfigurationRevision);
    }

    [Fact]
    public void The_revision_starts_at_one_and_is_always_stored()
    {
        var service = Service(Direct, new ActiveWebServiceLifecycle());
        Assert.Equal(1, service.ConfigurationRevision);

        var document = service.UpdateImageTag("v2").ToBsonDocument();

        Assert.Equal(new BsonInt64(2), document["ConfigurationRevision"]);
        Assert.Equal(2, BsonSerializer.Deserialize<WebService>(document).ConfigurationRevision);
    }

    private static void AssertMoved(WebService before, WebService after)
    {
        Assert.Equal(before.ConfigurationRevision + 1, after.ConfigurationRevision);
        Assert.Equal(before.ActiveRevision + 1, after.ActiveRevision);
    }

    private static void AssertKept(WebService before, WebService after)
    {
        Assert.Equal(before.ConfigurationRevision, after.ConfigurationRevision);
        Assert.Equal(before.ActiveRevision + 1, after.ActiveRevision);
    }

    private static WebService Service(WebServiceImage image, WebServiceLifecycle lifecycle) => WebServiceFactory.Create(
        "application",
        "6b800088b213917a38c38013",
        "6b800088b213917a38c38014",
        "6b800088b213917a38c38015",
        new WebServiceSpec(
            image,
            new WebServiceConfig
            {
                EnvironmentVariables = ImmutableDictionary<string, string>.Empty,
                PortMappings = ImmutableList<PortMapping>.Empty,
            },
            null,
            new ProbeSpec(
                WebServiceTestData.HttpCheck("/", "80"),
                WebServiceTestData.HttpCheck("/", "80"),
                WebServiceTestData.HttpCheck("/", "80")),
            InternetAccess: false,
            Metrics: null,
            Command: null,
            Args: null,
            UserId: null),
        WebServiceExposure.Create(),
        WebServiceFactory.DefaultOptions with { Lifecycle = lifecycle });
}
