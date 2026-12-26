// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Encryption;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.DeploymentTargets.Application.Auditing;
using Pole.Features.DeploymentTargets.Application.Catalog;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Connections;
using Pole.Features.DeploymentTargets.Application.Credentials;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Application.References;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Outbox.Application.Writes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Sdk;
using k8s;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global3)]
public sealed class DeploymentTargetCredentialRewrapTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private AppendPlatformAuditRecord? _platformAudit;

    private AppendPlatformAuditRecord PlatformAudit =>
        _platformAudit ??= Database.PlatformAuditWriter(DeploymentTargetAudit.Actions);

    private const string KubeconfigToken = "rewrap-kubeconfig-token";
    private const string ServiceAccountToken = "rewrap-service-account-token";
    private const string KubernetesServer = "https://rewrap.pole.test:6443";

    private static readonly Lazy<string> CertificateAuthorityData = new(CreateCertificateAuthorityData);

    public override async Task InitializeAsync() => await base.InitializeAsync();

    public override Task DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task RewrapAllAsync_RewrapsEveryCredentialKind_AndIsIdempotent()
    {
        using var encryption = RotationEncryptionScope.Create();
        var oldConnectionService = CreateConnectionService(encryption.OldService);
        var kubeconfigTargetId = ObjectId.GenerateNewId().ToString();
        var serviceAccountTargetId = ObjectId.GenerateNewId().ToString();

        using var preparedKubeconfig = Assert.IsType<PreparedDeploymentTargetConnection>(
            (await oldConnectionService.PrepareAsync(
                kubeconfigTargetId,
                connectionVersion: 1,
                new KubeconfigConnectionInput(CreateKubeconfig()))).Value);
        using var preparedServiceAccount = Assert.IsType<PreparedDeploymentTargetConnection>(
            (await oldConnectionService.PrepareAsync(
                serviceAccountTargetId,
                connectionVersion: 1,
                new ServiceAccountConnectionInput(
                    KubernetesServer,
                    CertificateAuthorityData.Value,
                    ServiceAccountToken))).Value);

        var kubeconfigConnection = Assert.IsType<KubeconfigDeploymentTargetConnection>(preparedKubeconfig.Connection);
        var serviceAccountConnection = Assert.IsType<ServiceAccountDeploymentTargetConnection>(
            preparedServiceAccount.Connection);
        var inClusterTarget = CreateTarget(
            ObjectId.GenerateNewId().ToString(),
            DeploymentTargetConnectionFactory.CreateInCluster(1));
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync(
        [
            CreateTarget(kubeconfigTargetId, kubeconfigConnection),
            CreateTarget(serviceAccountTargetId, serviceAccountConnection),
            inClusterTarget,
        ]);

        var service = new MongoRewrapDeploymentTargetCredentials(
            Fixture.DbContext.DeploymentTargets,
            encryption.RotatingService,
            new MongoRunTransaction(Fixture.Client),
            PlatformAudit);
        var wrongKey = encryption.RotatingService.ActiveKey with
        {
            KeyVersion = 99,
        };

        var rejected = await service.InvokeAsync(wrongKey, TestAuditActors.User);
        Assert.IsType<DeploymentTargetCredentialRewrapConflict>(
            Assert.IsType<DeploymentTargetCredentialRewrapConflict>(rejected.Value));
        Assert.Empty(await Database.PlatformAuditRecordsAsync(DeploymentTargetAudit.CredentialsRewrapRequested));

        var first = Assert.IsType<DeploymentTargetCredentialRewrapSummary>(
            (await service.InvokeAsync(encryption.RotatingService.ActiveKey, TestAuditActors.User)).Value);

        Assert.Equal(2, first.Examined);
        Assert.Equal(2, first.Rewrapped);
        Assert.Equal(0, first.ConcurrentChanges);

        var stored = await Fixture.DbContext
            .DeploymentTargets
            .Find(target => target.Id == kubeconfigTargetId || target.Id == serviceAccountTargetId)
            .ToListAsync();
        var storedKubeconfig = Assert.IsType<KubeconfigDeploymentTargetConnection>(
            stored.Single(target => target.Id == kubeconfigTargetId).Connection);
        var storedServiceAccount = Assert.IsType<ServiceAccountDeploymentTargetConnection>(
            stored.Single(target => target.Id == serviceAccountTargetId).Connection);
        AssertRewrapped(kubeconfigConnection.EncryptedKubeconfig, storedKubeconfig.EncryptedKubeconfig);
        AssertRewrapped(serviceAccountConnection.EncryptedCredential, storedServiceAccount.EncryptedCredential);
        Assert.Equal(
            kubeconfigConnection with { EncryptedKubeconfig = storedKubeconfig.EncryptedKubeconfig },
            storedKubeconfig);
        Assert.Equal(
            serviceAccountConnection with { EncryptedCredential = storedServiceAccount.EncryptedCredential },
            storedServiceAccount);
        Assert.Equal(
            inClusterTarget.Connection,
            (await Fixture.DbContext.DeploymentTargets.Find(target => target.Id == inClusterTarget.Id).SingleAsync())
            .Connection);

        var newOnlyConnectionService = CreateConnectionService(encryption.NewOnlyService);
        using var resolvedKubeconfig = Assert.IsAssignableFrom<IKubernetes>(
            (await newOnlyConnectionService.CreateAsync(kubeconfigTargetId, storedKubeconfig)).Value);
        using var resolvedServiceAccount = Assert.IsAssignableFrom<IKubernetes>(
            (await newOnlyConnectionService.CreateAsync(serviceAccountTargetId, storedServiceAccount)).Value);

        Assert.IsType<StoredDeploymentTargetConnectionUnavailable>(
            (await oldConnectionService.CreateAsync(kubeconfigTargetId, storedKubeconfig)).Value);
        Assert.IsType<StoredDeploymentTargetConnectionUnavailable>(
            (await oldConnectionService.CreateAsync(serviceAccountTargetId, storedServiceAccount)).Value);

        var second = Assert.IsType<DeploymentTargetCredentialRewrapSummary>(
            (await service.InvokeAsync(encryption.RotatingService.ActiveKey, TestAuditActors.User)).Value);
        Assert.Equal(2, second.Examined);
        Assert.Equal(0, second.Rewrapped);
        Assert.Equal(0, second.ConcurrentChanges);

        var key = encryption.RotatingService.ActiveKey;
        var requests = await Database.PlatformAuditRecordsAsync(DeploymentTargetAudit.CredentialsRewrapRequested);
        Assert.Equal(2, requests.Count);
        Assert.All(
            requests,
            record =>
            {
                Assert.Equal(new UserAuditActorRecord("test-user", null), record.Actor);
                Assert.Equal(("pole/encryption-key", key.KeyId), (record.Subjects[0].Type, record.Subjects[0].Id));
                Assert.Equal(
                    [
                        new AuditChangeRecord("providerId", new AuditChangeValuesRecord(null, key.ProviderId)),
                        new AuditChangeRecord("keyId", new AuditChangeValuesRecord(null, key.KeyId)),
                        new AuditChangeRecord(
                            "keyVersion",
                            new AuditChangeValuesRecord(null, key.KeyVersion.ToString(CultureInfo.InvariantCulture))),
                        new AuditChangeRecord(
                            "keyWrapAlgorithm",
                            new AuditChangeValuesRecord(null, key.KeyWrapAlgorithm)),
                        new AuditChangeRecord(
                            "keyWrapAlgorithmVersion",
                            new AuditChangeValuesRecord(
                                null,
                                key.KeyWrapAlgorithmVersion.ToString(CultureInfo.InvariantCulture))),
                    ],
                    record.Changes);
            });
        var raw
            = (await Database.PlatformAuditRecords().Find(FilterDefinition<PlatformAuditRecord>.Empty).ToListAsync())
            .ToJson();
        Assert.DoesNotContain(ServiceAccountToken, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(KubeconfigToken, raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RewrapAllAsync_RewrapsNothing_WhenTheRequestCannotBeRecorded()
    {
        using var encryption = RotationEncryptionScope.Create();
        var oldConnectionService = CreateConnectionService(encryption.OldService);
        var targetId = ObjectId.GenerateNewId().ToString();
        using var prepared = Assert.IsType<PreparedDeploymentTargetConnection>(
            (await oldConnectionService.PrepareAsync(
                targetId,
                connectionVersion: 1,
                new KubeconfigConnectionInput(CreateKubeconfig()))).Value);
        var original = CreateTarget(targetId, prepared.Connection);
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(original);
        var service = new MongoRewrapDeploymentTargetCredentials(
            Fixture.DbContext.DeploymentTargets,
            encryption.RotatingService,
            new MongoRunTransaction(Fixture.Client),
            (
                _, _,
                _) => throw new InvalidOperationException("The audit store is unavailable."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InvokeAsync(
            encryption.RotatingService.ActiveKey,
            TestAuditActors.User));

        var stored = await Fixture.DbContext.DeploymentTargets.Find(target => target.Id == targetId).SingleAsync();
        var originalEnvelope = Assert.IsType<KubeconfigDeploymentTargetConnection>(original.Connection)
            .EncryptedKubeconfig;
        var storedEnvelope = Assert.IsType<KubeconfigDeploymentTargetConnection>(stored.Connection).EncryptedKubeconfig;
        Assert.Equal(originalEnvelope.KeyEncryptionKeyId, storedEnvelope.KeyEncryptionKeyId);
        Assert.Equal(originalEnvelope.KeyEncryptionKeyVersion, storedEnvelope.KeyEncryptionKeyVersion);
        Assert.Empty(await Database.PlatformAuditRecordsAsync(DeploymentTargetAudit.CredentialsRewrapRequested));
    }

    [Fact]
    public async Task MetadataUpdate_DoesNotRestoreEnvelopeReadBeforeConcurrentRewrap()
    {
        using var encryption = RotationEncryptionScope.Create();
        var oldConnectionService = CreateConnectionService(encryption.OldService);
        var targetId = ObjectId.GenerateNewId().ToString();
        using var prepared = Assert.IsType<PreparedDeploymentTargetConnection>(
            (await oldConnectionService.PrepareAsync(
                targetId,
                connectionVersion: 1,
                new ServiceAccountConnectionInput(
                    KubernetesServer,
                    CertificateAuthorityData.Value,
                    ServiceAccountToken))).Value);
        var original = CreateTarget(targetId, prepared.Connection);
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(original);
        var rewrapService = new MongoRewrapDeploymentTargetCredentials(
            Fixture.DbContext.DeploymentTargets,
            encryption.RotatingService,
            new MongoRunTransaction(Fixture.Client),
            PlatformAudit);
        var timeProvider = new CallbackTimeProvider(
            DateTimeOffset.UtcNow.AddMinutes(1),
            () =>
            {
                var summary = Assert.IsType<DeploymentTargetCredentialRewrapSummary>(
                    rewrapService.InvokeAsync(encryption.RotatingService.ActiveKey, TestAuditActors.User)
                        .GetAwaiter()
                        .GetResult()
                        .Value);
                Assert.Equal(1, summary.Rewrapped);
            });
        var handler = new UpdateDeploymentTargetHandler(
            LoadById,
            LoadDefaultId,
            new MongoPersistUpdatedDeploymentTarget(
                Fixture.DbContext.DeploymentTargets,
                CreateNoPublicBaseDomainReferences(),
                CreateNoOverlappingPublicBaseDomain(),
                new MongoRunTransaction(Fixture.Client).InvokeOutcomeAsync,
                new MongoStoreOutboxWrites(Fixture.Database.GetCollection<OutboxMessage>("OutboxMessages")).InvokeAsync,
                PlatformAudit).InvokeAsync,
            new NoOpClientCache().Invalidate,
            timeProvider);

        var result = await handler.HandleAsync(
            new UpdateDeploymentTargetRequest(
                targetId,
                new UpdateDeploymentTargetRequestBody(
                    "Updated while rewrapping",
                    Enabled: true,
                    AcceptsWorkloads: true,
                    original.WorkloadConfiguration.ToRequestBody(),
                    original.Revision),
                TestAuditActors.CurrentUser));

        var response = result switch
        {
            DeploymentTargetDto value => value,
            _ => throw new XunitException("Expected a successful update outcome."),
        };
        Assert.Equal("Updated while rewrapping", response.DisplayName);
        var stored = await Fixture.DbContext.DeploymentTargets.Find(target => target.Id == targetId).SingleAsync();
        var storedConnection = Assert.IsType<ServiceAccountDeploymentTargetConnection>(stored.Connection);
        Assert.Equal("new", storedConnection.EncryptedCredential.KeyEncryptionKeyId);
        Assert.Equal(2, storedConnection.EncryptedCredential.KeyEncryptionKeyVersion);
        using var resolved = Assert.IsAssignableFrom<IKubernetes>(
            (await CreateConnectionService(encryption.NewOnlyService).CreateAsync(targetId, storedConnection)).Value);
    }

    private static void AssertRewrapped(EncryptedValue oldEnvelope, EncryptedValue newEnvelope)
    {
        Assert.Equal("new", newEnvelope.KeyEncryptionKeyId);
        Assert.Equal(2, newEnvelope.KeyEncryptionKeyVersion);
        Assert.True(oldEnvelope.Ciphertext.SequenceEqual(newEnvelope.Ciphertext));
        Assert.True(oldEnvelope.Nonce.SequenceEqual(newEnvelope.Nonce));
        Assert.True(oldEnvelope.AuthenticationTag.SequenceEqual(newEnvelope.AuthenticationTag));
    }

    private static DeploymentTargetConnectionOperations CreateConnectionService(
        IEnvelopeEncryptionService encryptionService)
    {
        var protector = new DeploymentTargetConnectionProtector(encryptionService);
        return new DeploymentTargetConnectionOperations(
            new DeploymentTargetConnectionPreparer(protector).InvokeAsync,
            new DeploymentTargetKubernetesClientFactory(protector).InvokeAsync);
    }

    private static DeploymentTarget CreateTarget(string id, DeploymentTargetConnection connection)
    {
        var now = DateTime.UtcNow;
        return DeploymentTargetFactory.Create(
            "target-" + id,
            $"Rewrap target {id}",
            $"cluster-{id}",
            connection,
            DeploymentTargetHealth.Unknown(connection.Version),
            DeploymentTargetCapabilities.Unknown(connection.Version),
            DeploymentTargetTestData.CreateWorkloadConfiguration(),
            enabled: true,
            acceptsWorkloads: true,
            new DeploymentTargetFactory.CreateOptions(id, now));
    }

    private static string CreateKubeconfig() => $"""
                                                 apiVersion: v1
                                                 kind: Config
                                                 current-context: pole-context
                                                 clusters:
                                                 - name: pole-cluster
                                                   cluster:
                                                     server: {KubernetesServer}
                                                     certificate-authority-data: {CertificateAuthorityData.Value}
                                                 contexts:
                                                 - name: pole-context
                                                   context:
                                                     cluster: pole-cluster
                                                     user: pole-user
                                                 users:
                                                 - name: pole-user
                                                   user:
                                                     token: {KubeconfigToken}
                                                 """;

    private static string CreateCertificateAuthorityData()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=pole-rewrap-test-ca",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()));
    }

    private EnsureNoOverlappingDeploymentTargetPublicBaseDomain CreateNoOverlappingPublicBaseDomain() =>
        new MongoEnsureNoOverlappingDeploymentTargetPublicBaseDomain(
            Fixture.DbContext.DeploymentTargets,
            Fixture.Database.GetCollection<DeploymentTargetPublicBaseDomainAdmissionFence>(
                DeploymentTargetPublicBaseDomainAdmissionFence.CollectionName)).InvokeAsync;

    private EnsureNoDeploymentTargetPublicBaseDomainReferences CreateNoPublicBaseDomainReferences() =>
        new MongoEnsureNoDeploymentTargetPublicBaseDomainReferences(Fixture.DbContext.DeploymentTargetReferences)
            .InvokeAsync;

    private Task<DeploymentTarget?> LoadById(string id, CancellationToken cancellationToken) =>
        LoadTargetAsync(id, cancellationToken);

    private async Task<DeploymentTarget?> LoadTargetAsync(string id, CancellationToken cancellationToken) =>
        await Fixture.DbContext.DeploymentTargets.Find(item => item.Id == id).FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> LoadDefaultId(CancellationToken cancellationToken) => await Fixture.DbContext
        .DeploymentTargetSettings
        .Find(item => item.Id == DeploymentTargetSettings.SingletonId)
        .Project(item => item.DefaultDeploymentTargetId)
        .FirstOrDefaultAsync(cancellationToken);

    private sealed class DeploymentTargetConnectionOperations(
        PrepareDeploymentTargetConnection prepareDeploymentTargetConnection,
        CreateDeploymentTargetKubernetesClient createDeploymentTargetKubernetesClient
    )
    {
        public ValueTask<PrepareDeploymentTargetConnectionOutcome> PrepareAsync(
            string deploymentTargetId,
            long connectionVersion,
            DeploymentTargetConnectionInput input,
            CancellationToken cancellationToken = default) => prepareDeploymentTargetConnection(
            deploymentTargetId,
            connectionVersion,
            input,
            cancellationToken);

        public ValueTask<CreateStoredKubernetesClientOutcome> CreateAsync(
            string deploymentTargetId,
            DeploymentTargetConnection connection,
            CancellationToken cancellationToken = default) => createDeploymentTargetKubernetesClient(
            deploymentTargetId,
            connection,
            cancellationToken);
    }

    private sealed class NoOpClientCache
    {
        public void Invalidate(string deploymentTargetId)
        {
        }
    }

    private sealed class CallbackTimeProvider(
        DateTimeOffset utcNow,
        Action callback
    ) : TimeProvider
    {
        private int _called;

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref _called, 1) == 0)
                callback();
            return utcNow;
        }
    }

    private sealed class RotationEncryptionScope : IDisposable
    {
        private readonly string _directory;
        private readonly LocalKeyFileKeyEncryptionProvider[] _providers;

        private RotationEncryptionScope(
            string directory,
            LocalKeyFileKeyEncryptionProvider[] providers,
            IEnvelopeEncryptionService oldService,
            IEnvelopeEncryptionService rotatingService,
            IEnvelopeEncryptionService newOnlyService)
        {
            _directory = directory;
            _providers = providers;
            OldService = oldService;
            RotatingService = rotatingService;
            NewOnlyService = newOnlyService;
        }

        public IEnvelopeEncryptionService OldService { get; }

        public IEnvelopeEncryptionService RotatingService { get; }

        public IEnvelopeEncryptionService NewOnlyService { get; }

        public void Dispose()
        {
            foreach (var provider in _providers)
                provider.Dispose();

            var fullDirectory = Path.GetFullPath(_directory);
            var expectedParent = Path.GetFullPath(
                Path.Combine(Path.GetTempPath(), "pole-deployment-target-rewrap-tests"));
            if (!fullDirectory.StartsWith(
                    expectedParent + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Refusing to delete a rewrap test directory outside the expected temporary root.");

            if (Directory.Exists(fullDirectory))
                Directory.Delete(fullDirectory, recursive: true);
        }

        public static RotationEncryptionScope Create()
        {
            var parent = Path.Combine(Path.GetTempPath(), "pole-deployment-target-rewrap-tests");
            var directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var oldPath = WriteKey(directory, "old-v1.key");
            var newPath = WriteKey(directory, "new-v2.key");
            var oldProvider = CreateProvider("old", 1, ("old", 1, oldPath));
            var rotatingProvider = CreateProvider("new", 2, ("old", 1, oldPath), ("new", 2, newPath));
            var newOnlyProvider = CreateProvider("new", 2, ("new", 2, newPath));
            return new RotationEncryptionScope(
                directory,
                [oldProvider, rotatingProvider, newOnlyProvider],
                CreateService(oldProvider),
                CreateService(rotatingProvider),
                CreateService(newOnlyProvider));
        }

        private static string WriteKey(string directory, string fileName)
        {
            var path = Path.Combine(directory, fileName);
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                File.WriteAllText(path, Convert.ToBase64String(key));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }

            return path;
        }

        private static LocalKeyFileKeyEncryptionProvider CreateProvider(
            string activeId,
            int activeVersion,
            params (string Id, int Version, string Path)[] keys) => new(
            Options.Create(
                new LocalKeyFileOptions
                {
                    ActiveKeyId = activeId,
                    ActiveKeyVersion = activeVersion,
                    Keys = keys.Select(key => new LocalKeyFileKeyOptions
                        {
                            Id = key.Id,
                            Version = key.Version,
                            Path = key.Path,
                        })
                        .ToList(),
                }));

        private static IEnvelopeEncryptionService CreateService(LocalKeyFileKeyEncryptionProvider provider) =>
            new EnvelopeEncryptionService(
                [provider],
                Options.Create(
                    new EnvelopeEncryptionOptions
                    {
                        ActiveProviderId = LocalKeyFileKeyEncryptionProvider.StableProviderId,
                    }));
    }
}
