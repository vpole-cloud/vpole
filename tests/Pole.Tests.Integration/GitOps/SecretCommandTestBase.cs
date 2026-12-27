// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A Secret and its binding to one web service, made by a user and by a declaration.</summary>
public abstract class SecretCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Group = "demo";
    protected const string Consumer = "demo-api";
    protected const string Key = "API_TOKEN";

    private protected readonly CommandInterruption Interruption = new();

    private protected override ComparedResource Resource { get; } = new(
        "Secret",
        "Secrets",
        "pole.secrets/",
        "pole/secret.",
        IsWorkload: false);

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(Interruption);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(CommandInterruptionBehavior<,>));
    }

    /// <summary>The registration, and the ID of the binding inside the Secret.</summary>
    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource)
    {
        var registration = await Fixture.Database
            .GetCollection<BsonDocument>("ResourceRegistrations")
            .Find(new BsonDocument("ResourceId", resource["_id"].ToString()))
            .SingleAsync();
        return
        [
            new OwnedDocument(
                "registration",
                registration,
                resource["Bindings"].AsBsonArray.SingleOrDefault()?["_id"].ToString()),
        ];
    }

    protected static string BindingOf(string secret) => $"{secret}-access";

    private protected CreateSecret Creation(string name = Requested, SecretValues? values = null) =>
        new(Data.TenantId, name, Group, "", [Key], values);

    private protected BindSecret Binding(string secret = Requested, string? name = null) => new(
        Data.TenantId,
        secret,
        name ?? BindingOf(secret),
        new ResourceReference("WebService", Consumer),
        ImmutableDictionary<string, string>.Empty);

    private protected async Task<SupplySecretValues> SupplyingAsync(string secret, SecretValues values) => new(
        Data.TenantId,
        secret,
        values,
        [await VersionAsync(secret)]);

    private protected async Task<ResourceVersion> VersionAsync(string name)
    {
        var secret = await SecretAsync(name);
        return new ResourceVersion(secret.Id, secret.Revision);
    }

    private protected static SecretValues Values(params (string Key, string Value)[] values) =>
        new(values.ToDictionary(item => item.Key, item => item.Value));

    private protected Task<Secret> SecretAsync(string name) => Secrets.Find(item => item.Name == name).SingleAsync();

    /// <summary>The group and the web service, without a Secret.</summary>
    private protected static ManifestFile[] ConsumerManifests() =>
    [
        new(
            "group.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceGroup
              metadata:
                name: {{Group}}
              spec:
                description: Secret commands
              """),
        new(
            "service.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: WebService
              metadata:
                name: {{Consumer}}
              spec:
                resourceGroup: {{Group}}
                image: { server: docker.io, name: nginx, tag: "1" }
                placement: { computeProfile: {{NamedCatalogTestData.ProfileName}} }
                ports: [{ servicePort: 80, targetPort: "8080", protocol: TCP, name: http }]
                probes:
                  startup: {{Probe}}
                  readiness: {{Probe}}
                  liveness: {{Probe}}
              """),
    ];

    private static string Probe =>
        System.Text.Json.JsonSerializer.Serialize(TestData.ValidProbe(), DeclarationJson.Options);

    private protected static ManifestFile SecretManifest(string keys = Key, string purpose = "") => new(
        "secret.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: Secret
          metadata:
            name: {{Declared}}
          spec:
            resourceGroup: {{Group}}
            purpose: "{{purpose}}"
            keys: [{{keys}}]
          """);

    private protected static ManifestFile BindingManifest(string mappings = "{}", string? name = null) => new(
        "binding.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: SecretBinding
          metadata:
            name: {{name ?? BindingOf(Declared)}}
          spec:
            secret: {{Declared}}
            consumer: { kind: WebService, name: {{Consumer}} }
            keyMappings: {{mappings}}
          """);

    private protected static ManifestFile[] Declaration() =>
        [.. ConsumerManifests(), SecretManifest(), BindingManifest()];

    private protected async Task ApplyAsync(ManifestFile[] files, string commit = "snapshot")
    {
        var result = await Apply(files, commit: commit);
        if (result.Status == RepositoryPipelineStatus.ConfigurationApplied)
            return;
        var receipts = await Services
            .GetRequiredService<IMongoCollection<Pole.Features.GitOps.Domain.GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId)
            .ToListAsync();
        Assert.Fail($"{result.Status}: {string.Join(", ", receipts.Select(item => $"{item.Kind} {item.Blocker}"))}");
    }

    private protected static SecretSaved Saved(MediatorResult<SecretCommandOutcome> result)
    {
        if (result.Value is not SecretCommandOutcome outcome)
        {
            Assert.Fail($"The pipeline refused the command: {result.Value}");
            throw new InvalidOperationException();
        }

        if (outcome.Value is SecretCommandError error)
            Assert.Fail($"The command was refused: {error.Value}");
        return Assert.IsType<SecretSaved>(outcome.Value);
    }

    private protected static object Refused(MediatorResult<SecretCommandOutcome> result) => Assert
        .IsType<SecretCommandError>(Assert.IsType<SecretCommandOutcome>(result.Value).Value)
        .Value!;

    private protected static IMediatorRejection Rejection(MediatorResult<SecretCommandOutcome> result) =>
        Assert.IsType<PipelineRejected>(result.Value).Reason;

    /// <summary>Work without a user and without a role. Only the IDs that its command carries say what it may use.</summary>
    private protected sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
