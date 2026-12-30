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
    private const string HashAnnotation = "vpole.cloud/configuration-hash";
    private const string PlainValue = "plain-value-of-the-service";
    private const string FirstToken = "first-token-of-the-service";
    private const string SecondToken = "second-token-of-the-service";

    private readonly FakeKubernetesClientProvider _clusters = new();

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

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
            new FakeKubernetesApi().AddNamespace(deployment.ResolvedPlacement.KubernetesNamespace));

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
            first.Metadata.Annotations[PoleMetadataKeys.DeploymentGeneration],
            rotated.Metadata.Annotations[PoleMetadataKeys.DeploymentGeneration]);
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

    [Fact]
    public async Task A_read_names_the_Secret_beside_its_ID_until_it_is_gone()
    {
        var (service, secret) = await CreateServiceWithSecretAsync();

        Assert.Equal(
            new SecretEnvironmentReferenceDto(secret.Id, "token", "service-secret"),
            (await ReadAsync(service.Id)).Spec.Config.SecretEnvironmentReferences["TOKEN"]);

        await Fixture.Database.GetCollection<Secret>("Secrets").DeleteOneAsync(item => item.Id == secret.Id);
        Assert.Equal(
            new SecretEnvironmentReferenceDto(secret.Id, "token"),
            (await ReadAsync(service.Id)).Spec.Config.SecretEnvironmentReferences["TOKEN"]);
    }

    private async Task<WebServiceDto> ReadAsync(string id) => Assert.IsType<WebServiceDto>(
        (await Mediator.Send(new GetWebServiceByIdRequest(id, Data.TenantId))).AssertHandlerOutcome().Value);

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
        var request = Data.CreateWebServiceRequest(group.Name);
        var created = (await Mediator.Send(
            (request with
            {
                Body = request.Body with { Exposure = WebServiceExposureMode.Private },
            }).ToCommand())).AssertSuccess();
        var secret = Assert.IsType<Secret>(
            await new SecretUserCommands(Services, Data.User).CreateAsync(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "service-secret",
                Values(FirstToken, other: "unused")));
        Assert.IsType<Secret>(
            await new SecretUserCommands(Services, Data.User).BindAsync(
                group.TenantId,
                secret.Id,
                created.WebServiceId));
        var spec = TestData.ValidWebServiceSpec();
        (await Mediator.Send(
            Data.UpdateWebService(
                "web-api",
                spec with
                {
                    Config = spec.Config with
                    {
                        EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add("MODE", PlainValue),
                        SecretEnvironmentReferences
                        = ImmutableDictionary<string, SecretEnvironmentReferenceDto>.Empty.Add(
                            "TOKEN",
                            new SecretEnvironmentReferenceDto(secret.Id, "token")),
                    },
                },
                exposure: WebServiceExposureMode.Private,
                tags: request.Body.Tags,
                secrets: new Dictionary<string, string> { [secret.Id] = "service-secret" }))).AssertSuccess();
        var service = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        return (service, secret);
    }

    private async Task RotateAsync(
        Secret secret,
        long expectedVersion,
        string token,
        string other) => Assert.IsType<Secret>(
        await new SecretUserCommands(Services, Data.User).SupplyAsync(
            secret.TenantId,
            secret.Id,
            expectedVersion,
            Values(token, other)));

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
