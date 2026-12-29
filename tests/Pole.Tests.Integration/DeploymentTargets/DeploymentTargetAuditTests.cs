// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Audit.Domain;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global)]
public sealed class DeploymentTargetAuditTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.DeploymentTargets)
{
    private const string Targets = "/api/v1/platform/deployment-targets";
    private const string Namespace = "pole/deployment-target";
    private const string Token = "eyJhbGciOiJSUzI1NiJ9.audited-deployment-target-token";
    private const string RotatedToken = "eyJhbGciOiJSUzI1NiJ9.rotated-audited-deployment-target-token";
    private const string ServerUrl = "https://audited-cluster.test:6443";

    private static readonly Lazy<string> CertificateAuthorityData
        = new(DeploymentTargetApiTests.CreateCertificateAuthorityData);

    [Fact]
    public async Task Create_records_configuration_and_connection_kind_without_credentials()
    {
        SetPlatformAdmin();

        var target = await CreateAsync();

        var record = Assert.Single(await Records($"{Namespace}.created"));
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
        Assert.Equal((Namespace, target.Id, "Audited cluster"), Subject(record));
        Assert.Contains(Value("displayName", null, "Audited cluster"), record.Changes);
        Assert.Contains(Value("acceptsWorkloads", null, "true"), record.Changes);
        Assert.Contains(Value("ingress.ingressClassName", null, "traefik"), record.Changes);
        Assert.Contains(Value("connection.kind", null, "ServiceAccount"), record.Changes);
        Assert.Contains(Value("connection.version", null, "1"), record.Changes);
        await AssertNoCredentialsRecordedAsync();
    }

    [Fact]
    public async Task Update_records_changed_values_and_an_unchanged_or_stale_update_records_nothing()
    {
        SetPlatformAdmin();
        var target = await CreateAsync();

        var path = $"{Targets}/{target.Id}";
        using var unchanged = await Client.PutAsJsonAsync(path, UpdateBody(target, "Audited cluster"));
        using var renamed = await Client.PutAsJsonAsync(path, UpdateBody(target, "Renamed cluster"));
        using var stale = await Client.PutAsJsonAsync(path, UpdateBody(target, "Stale cluster"));

        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var record = Assert.Single(await Records($"{Namespace}.updated"));
        Assert.Equal((Namespace, target.Id, "Renamed cluster"), Subject(record));
        Assert.Equal([Value("displayName", "Audited cluster", "Renamed cluster")], record.Changes);
        Assert.Empty(await Records($"{Namespace}.network-policy-attested"));
    }

    [Fact]
    public async Task Network_policy_attestation_records_the_attested_values()
    {
        SetPlatformAdmin();
        var target = await CreateAsync();

        using var response = await Client.PutAsJsonAsync(
            $"{Targets}/{target.Id}/network-policy",
            new UpdateDeploymentTargetNetworkPolicyBody(NetworkPolicyEnforcement.Supported, false, target.Revision));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = Assert.Single(await Records($"{Namespace}.network-policy-attested"));
        Assert.Equal(
            [
                Value("networkPolicy.enforcement", null, "Supported"),
                Value("networkPolicy.allowIsolationNotEnforced", null, "false"),
                Value("networkPolicy.enforcedFromPodStart", null, "false"),
            ],
            record.Changes);
        Assert.Empty(await Records($"{Namespace}.updated"));

        using var confirmed = await Client.PutAsJsonAsync(
            $"{Targets}/{target.Id}/network-policy",
            new UpdateDeploymentTargetNetworkPolicyBody(
                NetworkPolicyEnforcement.Supported,
                false,
                target.Revision + 1,
                EnforcedFromPodStart: true));

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Contains(
            await Records($"{Namespace}.network-policy-attested"),
            item => item.Changes.Contains(Value("networkPolicy.enforcedFromPodStart", "false", "true")));
    }

    [Fact]
    public async Task Credential_rotation_records_the_connection_version_without_credentials()
    {
        SetPlatformAdmin();
        var target = await CreateAsync();

        using var response = await Client.PutAsJsonAsync(
            $"{Targets}/{target.Id}/credentials",
            new RotateDeploymentTargetCredentialsRequestBody(target.Revision, Connection(RotatedToken)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = Assert.Single(await Records($"{Namespace}.credentials-rotated"));
        Assert.Equal(
            [
                Value("connection.kind", "ServiceAccount", "ServiceAccount"),
                Value("connection.version", "1", "2"),
            ],
            record.Changes);
        await AssertNoCredentialsRecordedAsync();
    }

    [Fact]
    public async Task Delete_records_the_request_once_and_the_deletion_after_references_are_released()
    {
        SetPlatformAdmin();
        var target = await CreateAsync();
        // The connected cluster cannot be deleted. Without the setting, this target is not the default one.
        await Fixture.DbContext.DeploymentTargetSettings.DeleteOneAsync(settings =>
            settings.DefaultDeploymentTargetId == target.Id);
        var reference = DeploymentTargetReferenceFactory.Create(
            target.Id,
            "pole/test-owner",
            "owner-1",
            new DeploymentTargetReferenceFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.DbContext.DeploymentTargetReferences.InsertOneAsync(reference);

        using var referenced = await Client.DeleteAsync($"{Targets}/{target.Id}");
        using var stillReferenced = await Client.DeleteAsync($"{Targets}/{target.Id}");
        await Fixture.DbContext.DeploymentTargetReferences.DeleteOneAsync(item => item.Id == reference.Id);
        using var deleted = await Client.DeleteAsync($"{Targets}/{target.Id}");
        using var repeated = await Client.DeleteAsync($"{Targets}/{target.Id}");

        Assert.Equal(HttpStatusCode.Conflict, referenced.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stillReferenced.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, repeated.StatusCode);
        var requested = Assert.Single(await Records($"{Namespace}.deletion-requested"));
        var record = Assert.Single(await Records($"{Namespace}.deleted"));
        Assert.Equal((Namespace, target.Id, "Audited cluster"), Subject(requested));
        Assert.Equal((Namespace, target.Id, "Audited cluster"), Subject(record));
        Assert.Empty(requested.Changes);
        Assert.Empty(record.Changes);
    }

    [Fact]
    public async Task Deleting_the_default_target_records_nothing()
    {
        SetPlatformAdmin();
        var target = await CreateAsync();

        using var response = await Client.DeleteAsync($"{Targets}/{target.Id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await Records($"{Namespace}.deletion-requested"));
        Assert.Empty(await Records($"{Namespace}.deleted"));
    }

    [Fact]
    public async Task Rewrap_records_the_requested_key_and_a_rejected_key_records_nothing()
    {
        SetPlatformAdmin();
        await CreateAsync();
        var key = ApiServices.GetRequiredService<IEnvelopeEncryptionService>().ActiveKey;

        using var rejected = await Client.PostAsJsonAsync(
            "/api/v1/platform/encryption/deployment-target-credentials/rewrap",
            RewrapBody(key with { KeyVersion = key.KeyVersion + 1 }));
        using var accepted = await Client.PostAsJsonAsync(
            "/api/v1/platform/encryption/deployment-target-credentials/rewrap",
            RewrapBody(key));

        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var record = Assert.Single(await Records($"{Namespace}.credentials-rewrap-requested"));
        Assert.Equal(("pole/encryption-key", key.KeyId), (record.Subjects[0].Type, record.Subjects[0].Id));
        Assert.Contains(Value("providerId", null, key.ProviderId), record.Changes);
        await AssertNoCredentialsRecordedAsync();
    }

    private async Task<DeploymentTargetDto> CreateAsync()
    {
        using var response = await Client.PostAsJsonAsync(
            $"{Targets}/",
            new CreateDeploymentTargetRequestBody(
                "audited-cluster",
                "Audited cluster",
                Enabled: true,
                AcceptsWorkloads: true,
                DeploymentTargetTestData.CreateWorkloadConfigurationBody(),
                Connection(Token)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeploymentTargetDto>())!;
    }

    private async Task AssertNoCredentialsRecordedAsync()
    {
        var raw = (await Fixture.Database
            .PlatformAuditRecords()
            .Find(FilterDefinition<PlatformAuditRecord>.Empty)
            .ToListAsync()).ToJson();
        Assert.DoesNotContain(Token, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(RotatedToken, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(CertificateAuthorityData.Value, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("audited-cluster.test", raw, StringComparison.Ordinal);
    }

    private Task<List<PlatformAuditRecord>> Records(string actionId) =>
        Fixture.Database.PlatformAuditRecordsAsync(actionId);

    private static (string, string, string) Subject(PlatformAuditRecord record) =>
        (record.Subjects[0].Type, record.Subjects[0].Id, record.Subjects[0].Name);

    private static AuditChangeRecord Value(
        string field,
        string? before,
        string? after) => new(field, new AuditChangeValuesRecord(before, after));

    private static UpdateDeploymentTargetRequestBody UpdateBody(DeploymentTargetDto target, string displayName) => new(
        displayName,
        target.Enabled,
        target.AcceptsWorkloads,
        target.WorkloadConfiguration.ToRequestBody(),
        target.Revision);

    private static DeploymentTargetConnectionRequestBody Connection(string token) => new(
        "ServiceAccount",
        ServerUrl: ServerUrl,
        CertificateAuthorityData: CertificateAuthorityData.Value,
        Token: token);

    private static RewrapDeploymentTargetCredentialsRequestBody RewrapBody(EnvelopeEncryptionKeyReference key) => new(
        key.ProviderId,
        key.KeyId,
        key.KeyVersion,
        key.KeyWrapAlgorithm,
        key.KeyWrapAlgorithmVersion);

    private void SetPlatformAdmin() => Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
}
