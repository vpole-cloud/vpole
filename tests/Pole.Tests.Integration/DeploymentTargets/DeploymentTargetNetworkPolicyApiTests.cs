// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global3)]
public sealed class DeploymentTargetNetworkPolicyApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.DeploymentTargets)
{
    [Fact]
    public async Task AttestationRequiresPlatformAdmin_AndUnknownTargetIsNotEligible()
    {
        var target = DeploymentTargetNetworkPolicyTests.Target();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        await Fixture.DbContext.DeploymentTargetSettings.InsertOneAsync(
            DeploymentTargetSettings.Create(target.Id, target.CreatedAtUtc));
        var body = new UpdateDeploymentTargetNetworkPolicyBody(
            NetworkPolicyEnforcement.Supported,
            false,
            target.Revision);
        var response = await Client.PutAsJsonAsync(
            $"/api/v1/platform/deployment-targets/{target.Id}/network-policy",
            body);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(
            await Fixture.DbContext
                .DeploymentTargets
                .Find(DeploymentTargetFilters.AcceptingNewWorkloads())
                .ToListAsync());

        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        response = await Client.PutAsJsonAsync($"/api/v1/platform/deployment-targets/{target.Id}/network-policy", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = (await response.Content.ReadFromJsonAsync<DeploymentTargetDto>())!;
        Assert.Equal(NetworkPolicyReadiness.EnforcementAttested, updated.NetworkPolicy.Readiness);
        Assert.True(updated.IsDefault);
        var attestationJson = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"enforcement\":\"Supported\"", attestationJson);
        Assert.Contains("\"readiness\":\"EnforcementAttested\"", attestationJson);
        Assert.Equal(target.Revision + 1, updated.Revision);
        Assert.Equal(target.WorkloadConfiguration.Revision + 1, updated.WorkloadConfiguration.Revision);
        Assert.Single(
            await Fixture.DbContext
                .DeploymentTargets
                .Find(DeploymentTargetFilters.AcceptingNewWorkloads())
                .ToListAsync());
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await Client.PutAsJsonAsync($"/api/v1/platform/deployment-targets/{target.Id}/network-policy", body))
            .StatusCode);

        response = await Client.PutAsJsonAsync(
            $"/api/v1/platform/deployment-targets/{target.Id}/network-policy",
            body with
            {
                Enforcement = NetworkPolicyEnforcement.Unsupported,
                Revision = updated.Revision,
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(
            await Fixture.DbContext
                .DeploymentTargets
                .Find(DeploymentTargetFilters.AcceptingNewWorkloads())
                .ToListAsync());
    }

    [Fact]
    public async Task ConfirmationFromPodStart_IsKeptWhenARequestLeavesItOut()
    {
        var target = DeploymentTargetNetworkPolicyTests.Target();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        await Fixture.DbContext.DeploymentTargetSettings.InsertOneAsync(
            DeploymentTargetSettings.Create(target.Id, target.CreatedAtUtc));
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var first = await AttestAsync(new { enforcement = "Supported", revision = target.Revision });
        Assert.False(first.NetworkPolicy.EnforcedFromPodStart);
        var confirmed = await AttestAsync(
            new { enforcement = "Supported", revision = first.Revision, enforcedFromPodStart = true });
        Assert.True(confirmed.NetworkPolicy.EnforcedFromPodStart);
        var kept = await AttestAsync(new { enforcement = "Supported", revision = confirmed.Revision });
        Assert.True(kept.NetworkPolicy.EnforcedFromPodStart);

        using var refused = await PutAsync(
            new
            {
                enforcement = "Unsupported",
                allowIsolationNotEnforced = true,
                revision = kept.Revision,
                enforcedFromPodStart = true,
            });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        async Task<DeploymentTargetDto> AttestAsync(object body)
        {
            using var response = await PutAsync(body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<DeploymentTargetDto>())!;
        }

        Task<HttpResponseMessage> PutAsync(object body) => Client.PutAsJsonAsync(
            $"/api/v1/platform/deployment-targets/{target.Id}/network-policy",
            body);
    }

    [Fact]
    public async Task MongoAdmissionFence_UsesSerializedEnumAndCurrentConnection_IndependentlyPerTarget()
    {
        await Fixture.DbContext.AllowSeveralDeploymentTargetsAsync();
        var supported = DeploymentTargetNetworkPolicyTests.Attest(
            DeploymentTargetNetworkPolicyTests.Target(),
            NetworkPolicyEnforcement.Supported,
            false);
        var unsupported = DeploymentTargetNetworkPolicyTests.Attest(
            DeploymentTargetNetworkPolicyTests.Target(),
            NetworkPolicyEnforcement.Unsupported,
            false);
        var overridden = DeploymentTargetNetworkPolicyTests.Attest(
            DeploymentTargetNetworkPolicyTests.Target(),
            NetworkPolicyEnforcement.Unknown,
            true);
        var unknown = DeploymentTargetNetworkPolicyTests.Target();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([supported, unsupported, overridden, unknown]);
        var eligible = await Fixture.DbContext
            .DeploymentTargets
            .Find(DeploymentTargetFilters.AcceptingNewWorkloads())
            .ToListAsync();
        Assert.Equal(new[] { supported.Id, overridden.Id }.Order(), eligible.Select(item => item.Id).Order());
        await Fixture.DbContext.DeploymentTargets.UpdateOneAsync(
            item => item.Id == supported.Id,
            Builders<DeploymentTarget>.Update.Set(
                item => item.Connection,
                DeploymentTargetConnectionFactory.CreateInCluster(2)));
        eligible = await Fixture.DbContext
            .DeploymentTargets
            .Find(DeploymentTargetFilters.AcceptingNewWorkloads())
            .ToListAsync();
        Assert.Equal(overridden.Id, Assert.Single(eligible).Id);
    }
}
