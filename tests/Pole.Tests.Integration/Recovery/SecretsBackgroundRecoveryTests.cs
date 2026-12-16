using System.Text;
using System.Text.Json;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Projections;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.Recovery;

[Collection(IntegrationTestCollection.Global2)]
public sealed class SecretsBackgroundRecoveryTests(
    MongoReplicaSetFixture fixture
) : BackgroundRecoveryTests(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secret_recovery_projects_each_tenants_values_and_removes_only_the_orphan(bool embedded)
    {
        var target = new ManifestTarget();
        await RunAsync(
            embedded,
            async (database, services) =>
            {
                var now = DateTime.UtcNow;
                var projections = database.Database.GetCollection<SecretProjection>("SecretProjections");
                var consumer = Id(90);

                async Task<SecretProjection> SeedAsync(
                    string tenant,
                    int number,
                    string ns)
                {
                    var binding = SecretBinding.Create(
                        Id(91),
                        "pole/web-service",
                        consumer,
                        new AllSecretDeployments(),
                        []);
                    var secret = SecretFactory.Create(
                            Id(number),
                            tenant,
                            Id(number + 10),
                            Id(number + 20),
                            "shared",
                            "fixture",
                            ["value"],
                            now)
                        .Bind(binding, now);
                    var cell = Id(number + 30);
                    var placement = ResolvedResourcePlacement.Create(
                        cell,
                        TestData.DefaultDeploymentTargetId,
                        ns,
                        1,
                        1,
                        ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
                        null,
                        ResourceDeploymentTestData.Compute(),
                        now);
                    var deployment = ResourceDeploymentFactory.Create(
                        tenant,
                        ResourceTypeId.Create("pole/web-service"),
                        consumer,
                        secret.ResourceGroupId,
                        secret.IsolationScopeId,
                        placement,
                        ResourcePlacementCapability.MultiTarget,
                        true,
                        ResourceDeploymentFactory.DefaultOptions with { Id = Id(number + 40), CreatedAtUtc = now });
                    await database.DbContext.ResourceDeployments.InsertOneAsync(deployment);
                    await database.Database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);
                    var encrypted = await services.GetRequiredService<EncryptSecretVersion>()(
                        secret,
                        new Dictionary<string, string> { ["value"] = "fixture-" + ns },
                        default);
                    await database.Database
                        .GetCollection<SecretVersion>("SecretVersions")
                        .InsertOneAsync(Assert.IsType<SecretVersion>(encrypted.Value));
                    return SecretProjectionFactory.Create(
                        secret,
                        binding,
                        deployment.Id,
                        cell,
                        TestData.DefaultDeploymentTargetId,
                        ns);
                }

                var a = await SeedAsync(TenantA, 11, "tenant-a");
                var b = await SeedAsync(TenantB, 12, "tenant-b");
                var orphan = b with
                {
                    Id = $"{TenantB}:{a.SecretId}:{b.DeploymentId}", SecretId = a.SecretId,
                    KubernetesName = $"pole-secret-{a.SecretId}-{b.DeploymentId}"
                };
                var audited = orphan.Deleted() with
                {
                    Id = $"{TenantB}:{Id(99)}:{b.DeploymentId}", SecretId = Id(99),
                    KubernetesName = $"pole-secret-{Id(99)}-{b.DeploymentId}", LastAttemptAtUtc = now
                };
                await projections.InsertManyAsync([a, orphan, audited]);
                var candidates
                    = await services.GetRequiredService<LoadSecretProjectionCandidates>()(
                        null,
                        now.AddMinutes(-30),
                        default);
                Assert.Equal(
                    new[] { (TenantA, a.SecretId), (TenantB, a.SecretId), (TenantB, b.SecretId) }.Order(),
                    candidates.Select(x => (x.TenantId, x.SecretId)).Order());

                await services.GetRequiredService<SecretProjectionRecoveryJob>().RecoverAsync();

                Assert.Equal(
                    new[]
                    {
                        (TenantA, a.SecretId, "tenant-a", "fixture-tenant-a"),
                        (TenantB, b.SecretId, "tenant-b", "fixture-tenant-b")
                    },
                    target.Applied.Order());
                Assert.Equal(orphan.Id, Assert.Single(target.Deleted));
                var rows
                    = (await projections.Find(FilterDefinition<SecretProjection>.Empty).ToListAsync()).ToDictionary(x =>
                        x.Id);
                Assert.Equal(4, rows.Count);
                foreach (var projection in new[] { a, b })
                {
                    Assert.IsType<ReadySecretProjection>(rows[projection.Id].State);
                    Assert.Equal(projection.DesiredVersion, rows[projection.Id].AppliedVersion);
                }

                Assert.IsType<DeletedSecretProjection>(rows[orphan.Id].State);
                Assert.Equal(audited.StorageRevision, rows[audited.Id].StorageRevision);
                var messages = await database.DbContext
                    .OutboxMessages
                    .Find(FilterDefinition<OutboxMessage>.Empty)
                    .ToListAsync();
                var revisions = messages.Select(message =>
                {
                    Assert.Equal("pole.secrets/v1/secret-projection-changed", message.EventType);
                    var change = JsonSerializer.Deserialize<SecretProjectionChangedEvent>(
                        message.PayloadJson,
                        JsonSerializerOptions.Web)!;
                    Assert.Equal(rows[change.ProjectionId].TenantId, message.TenantId);
                    Assert.Equal(message.TenantId, change.EventCore.TenantId);
                    Assert.Equal(rows[change.ProjectionId].SecretId, change.SecretId);
                    return (change.ProjectionId, change.StorageRevision);
                });
                Assert.Equal(
                    new[] { a, b, orphan }.SelectMany(x => new[] { (x.Id, 2L), (x.Id, 3L) }).Order(),
                    revisions.Order());
            },
            services => services.AddSingleton<ISecretProjectionTarget>(target));
    }

    private sealed class ManifestTarget : ISecretProjectionTarget
    {
        public List<(string, string, string, string)> Applied { get; } = [];
        public List<string> Deleted { get; } = [];

        public async Task<SecretProjectionTargetOutcome> ApplyAsync(
            SecretProjection projection,
            Func<CancellationToken, Task<SecretProjectionManifestOutcome>> createManifest,
            CancellationToken ct)
        {
            var manifest = Assert.IsType<V1Secret>((await createManifest(ct)).Value);
            Assert.Equal(projection.KubernetesName, manifest.Metadata.Name);
            Applied.Add(
                (manifest.Metadata.Labels["pole.io/tenant-id"], manifest.Metadata.Labels["pole.io/secret-id"],
                    manifest.Metadata.NamespaceProperty, Encoding.UTF8.GetString(manifest.Data["value"])));
            return new SecretProjectionTargetSucceeded();
        }

        public Task<SecretProjectionTargetOutcome> DeleteAsync(SecretProjection projection, CancellationToken ct)
        {
            Deleted.Add(projection.Id);
            return Task.FromResult<SecretProjectionTargetOutcome>(new SecretProjectionTargetSucceeded());
        }
    }
}
