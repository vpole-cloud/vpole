// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ContainerRegistries.Contracts;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>Applies a service with the real Secrets feature: stored versions, projection and configuration hash.</summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceSecretRotationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string HashAnnotation = "pole.server/configurationHash";
    private const string PlainValue = "plain-value-of-the-service";
    private const string FirstToken = "first-token-of-the-service";
    private const string SecondToken = "second-token-of-the-service";

    private readonly FakeKubernetesClientProvider _clusters = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IKubernetesClientProvider>(_clusters);
        services.AddSingleton<ResolveRuntimeRegistryAccess>((_, _) =>
            throw new InvalidOperationException("The image needs no registry credentials."));
    }

    [Fact]
    public async Task Verification_of_the_same_generation_restarts_pods_only_after_a_loaded_value_was_rotated()
    {
        var (service, secret) = await CreateServiceWithSecretAsync();
        var deployment = await DbContext.ResourceDeployments.Find(item => item.ResourceId == service.Id).SingleAsync();
        var api = _clusters.Add(
            deployment.ResolvedPlacement.DeploymentTargetId,
            new FakeKubernetesApi()
                .AddNamespace(deployment.ResolvedPlacement.KubernetesNamespace)
                .RegisterCustomResource("monitoring.coreos.com", "v1", "servicemonitors", "ServiceMonitor"));

        var first = await ApplyAsync(api, deployment);
        var verified = await ApplyAsync(api, deployment);
        await RotateAsync(secret, 1, FirstToken, other: "changed");
        var otherKeyRotated = await ApplyAsync(api, deployment);
        await RotateAsync(secret, 2, SecondToken, other: "changed");
        var rotated = await ApplyAsync(api, deployment);

        Assert.Matches("^[0-9a-f]{64}$", first.Spec.Template.Metadata.Annotations[HashAnnotation]);
        AssertSameTemplate(first, verified);
        AssertSameTemplate(first, otherKeyRotated);
        Assert.NotEqual(
            first.Spec.Template.Metadata.Annotations[HashAnnotation],
            rotated.Spec.Template.Metadata.Annotations[HashAnnotation]);
        Assert.Equal(
            first.Metadata.Annotations[KubernetesWorkloadObservation.GenerationAnnotation],
            rotated.Metadata.Annotations[KubernetesWorkloadObservation.GenerationAnnotation]);
        Assert.All(
            [first, rotated],
            applied =>
            {
                var manifest = KubernetesJson.Serialize(applied);
                Assert.DoesNotContain(FirstToken, manifest, StringComparison.Ordinal);
                Assert.DoesNotContain(SecondToken, manifest, StringComparison.Ordinal);
                Assert.All([PlainValue, FirstToken, SecondToken], value => AssertNoPlainHash(value, manifest));
            });
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _clusters.Dispose();
    }

    private async Task<V1Deployment> ApplyAsync(FakeKubernetesApi api, ResourceDeployment deployment)
    {
        var result = await Services.GetRequiredService<WebServiceResourceDeploymentAdapter>()
            .ApplyAsync(new ResourceDeploymentReconciliationContext(deployment.ToReconciliationSnapshot()));
        Assert.True(
            result is ResourceDeploymentAdapterResult.Succeeded,
            (result as ResourceDeploymentAdapterResult.Failed)?.FailureCode);
        return Assert.Single(api.List<V1Deployment>(deployment.ResolvedPlacement.KubernetesNamespace));
    }

    private async Task<(WebService Service, Secret Secret)> CreateServiceWithSecretAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            request with
            {
                Body = request.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();
        var secret = Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistCreatedSecret>()(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "service-secret",
                "test",
                Values(FirstToken, other: "unused"),
                Data.Actor,
                default)).Value);
        Assert.IsType<Secret>(
            (await Services.GetRequiredService<PersistSecretBinding>()(
                group.TenantId,
                secret.Id,
                SecretBinding.Create(
                    ObjectId.GenerateNewId().ToString(),
                    WebServiceResourceDeployment.ResourceType.Value,
                    created.WebServiceId,
                    new AllSecretDeployments(),
                    []),
                Data.Actor,
                default)).Value);
        (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    request.Body.Spec with
                    {
                        Config = request.Body.Spec.Config with
                        {
                            EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add("MODE", PlainValue),
                            SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReferenceDto>
                                .Empty.Add("TOKEN", new SecretEnvironmentReferenceDto(secret.Id, "token")),
                        },
                    },
                    request.Body.Tags,
                    WebServiceExposureMode.Private),
                group.TenantId,
                Data.User))).AssertSuccess();
        var service = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        return (service, secret);
    }

    private async Task RotateAsync(
        Secret secret,
        long expectedVersion,
        string token,
        string other) => Assert.IsType<Secret>(
        (await Services.GetRequiredService<PersistRotatedSecret>()(
            secret.TenantId,
            secret.Id,
            expectedVersion,
            Values(token, other),
            Data.Actor,
            default)).Value);

    private static Dictionary<string, string> Values(string token, string other) => new()
    {
        ["token"] = token,
        ["other"] = other,
    };

    private static void AssertSameTemplate(V1Deployment expected, V1Deployment actual) => Assert.Equal(
        KubernetesJson.Serialize(expected.Spec.Template),
        KubernetesJson.Serialize(actual.Spec.Template));

    private static void AssertNoPlainHash(string value, string manifest)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        Assert.DoesNotContain(Convert.ToHexString(hash), manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(hash), manifest, StringComparison.Ordinal);
    }
}
