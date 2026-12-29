// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Primitives;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     The Telemetry repository is <c>source</c>; the service that it binds belongs to another repository and group.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class TelemetryDeclarationTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private const string BindingFile = "manifests/telemetry-binding.yaml";
    private const string DestinationFile = "manifests/destination.yaml";
    private const string GrantFile = "manifests/secret-binding.yaml";
    private const string GroupFile = "manifests/resource-group.yaml";

    private readonly List<GitOperationResult> _bindingResults = [];

    private Func<Task>? _afterBindingPlan;

    private IMongoCollection<TelemetryDestination> Destinations =>
        Fixture.Database.GetCollection<TelemetryDestination>("TelemetryDestinations");

    private IMongoCollection<TelemetryBinding> Bindings =>
        Fixture.Database.GetCollection<TelemetryBinding>("TelemetryBindings");

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        CommandsAfterPlan.Register(
            services,
            async operation =>
            {
                if (operation.Declaration.Address.Kind != "TelemetryBinding" || _afterBindingPlan is not { } step)
                    return;
                _afterBindingPlan = null;
                await step();
            },
            (operation, result) =>
            {
                if (operation.Declaration.Address.Kind == "TelemetryBinding")
                    _bindingResults.Add(result);
            });
    }

    [Fact]
    public async Task A_repository_configures_a_destination_and_binds_a_service_of_another_group()
    {
        var service = await ApplyServiceAsync();
        var files = ReadExample("telemetry");

        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);
        Assert.Contains("telemetry-secret-values-missing", await DiagnosticsAsync());
        Assert.Equal(0, await Bindings.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        await SupplyTelemetryAsync("authorization");
        await AssertAppliedAsync(files);

        var secret = await TelemetrySecretAsync();
        var destination = await DestinationAsync();
        var settings = Assert.IsType<ExternalTelemetrySettings>(destination.Settings);
        Assert.Equal(new TelemetrySecretKey(secret.Id, "authorization"), Assert.Single(settings.Headers).Value);
        var grant = Assert.Single(secret.Bindings);
        Assert.Equal((SecretBindingUsage.TelemetryExport, destination.Id), (grant.Usage, grant.Consumer.ResourceId));
        var binding = await BindingAsync();
        Assert.Equal((service.Id, "demo-api-telemetry"), (binding.ResourceId, binding.DeclarationName));
        Assert.NotEqual(destination.ResourceGroupId, binding.ResourceGroupId);
        Assert.Equal(destination.Id, Assert.IsType<DestinationDelivery>(binding.Delivery).DestinationId);

        var events = await BusinessEvents();
        await AssertAppliedAsync(files);
        Assert.Equal(events, await BusinessEvents());
        Assert.Equal(destination.Revision, (await DestinationAsync()).Revision);
        Assert.Equal(binding, await BindingAsync());

        foreach (var (id, action) in new[]
                 {
                     (destination.Id, "pole/telemetry-destination.created"), (service.Id, "pole/telemetry-binding.set"),
                 })
        {
            var record = Assert.Single(
                await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id),
                item => item.ActionId == action);
            Assert.Equal(source, Assert.IsType<AutomationAuditActorRecord>(record.Actor).SourceId);
        }
    }

    [Fact]
    public async Task Changed_settings_and_choices_keep_the_resources()
    {
        await ApplyServiceAsync();
        var files = await ApplyTelemetryAsync();
        var destination = await DestinationAsync();
        var binding = await BindingAsync();

        // The new key needs a new grant, which only the second phase of the destination can use.
        var rotated = files.Select(file => file with
            {
                Content = file.Content
                    .Replace("keys: [authorization]", "keys: [authorization, second]")
                    .Replace("key: authorization }", "key: second }")
                    .Replace("{ authorization: authorization }", "{ second: second }"),
            })
            .ToArray();
        await Apply(rotated);
        await SupplyTelemetryAsync("authorization", "second");
        await AssertAppliedAsync(rotated);
        var changed = await DestinationAsync();
        Assert.Equal((destination.Id, destination.Revision + 1), (changed.Id, changed.Revision));
        Assert.Equal(
            "second",
            Assert.Single(Assert.IsType<ExternalTelemetrySettings>(changed.Settings).Headers).Value.Key);

        await AssertAppliedAsync(
            WithSpec(rotated, BindingFile, "service: { kind: WebService, name: demo-api }", "optOut: true"));
        var optedOut = await BindingAsync();
        Assert.Equal((binding.Id, binding.Revision + 1), (optedOut.Id, optedOut.Revision));
        Assert.IsType<OptedOutDelivery>(optedOut.Delivery);
    }

    [Fact]
    public async Task Users_cannot_change_what_the_repository_manages()
    {
        await ApplyServiceAsync();
        await ApplyTelemetryAsync();
        var destination = await DestinationAsync();
        var binding = await BindingAsync();
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActorContext>().Establish(new UserActor(Data.UserId, null, false));
        var destinations = scope.ServiceProvider.GetRequiredService<TelemetryDestinationWrites>();
        var bindings = scope.ServiceProvider.GetRequiredService<TelemetryBindingWrites>();

        Assert.IsType<TelemetryDestinationGitOwned>(
            (await destinations.ChangeAsync(
                new ChangeTelemetryDestinationCommand(
                    Data.TenantId,
                    destination.Id,
                    destination.Revision,
                    destination.Settings,
                    TelemetrySecretGrants.WithDestination),
                default)).Value);
        Assert.IsType<TelemetryDestinationGitOwned>(
            (await destinations.DeleteAsync(
                new DeleteTelemetryDestinationCommand(Data.TenantId, destination.Id, destination.Revision),
                default)).Value);
        Assert.IsType<TelemetryBindingGitOwned>(
            (await bindings.SetAsync(
                new SetTelemetryBindingCommand(
                    Data.TenantId,
                    binding.ResourceType,
                    binding.ResourceId,
                    [new ResourceVersion(binding.Id, binding.Revision)],
                    new OptedOutDelivery()),
                default)).Value);
        Assert.IsType<TelemetryBindingGitOwned>(
            (await bindings.RemoveAsync(
                new RemoveTelemetryBindingCommand(
                    Data.TenantId,
                    binding.ResourceType,
                    binding.ResourceId,
                    [new ResourceVersion(binding.Id, binding.Revision)]),
                default)).Value);

        Assert.Equal(binding, await BindingAsync());
        Assert.Equal(destination.Revision, (await DestinationAsync()).Revision);
    }

    [Fact]
    public async Task A_user_binds_a_service_of_the_repository_and_blocks_its_declaration_until_the_choice_is_removed()
    {
        var service = await ApplyServiceAsync();
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActorContext>().Establish(new UserActor(Data.UserId, null, false));
        var bindings = scope.ServiceProvider.GetRequiredService<TelemetryBindingWrites>();
        var chosen = Assert.IsType<TelemetryBinding>(
            (await bindings.SetAsync(
                new SetTelemetryBindingCommand(
                    Data.TenantId,
                    WebServiceResourceDeployment.ResourceType.Value,
                    service.Id,
                    [new ResourceVersion(service.Id, 0)],
                    new OptedOutDelivery()),
                default)).Value);

        var files = ReadExample("telemetry");
        await Apply(files);
        await SupplyTelemetryAsync("authorization");

        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);
        Assert.Contains("telemetry-binding-exists", await DiagnosticsAsync());
        Assert.IsType<OptedOutDelivery>((await BindingAsync()).Delivery);

        // What "Default of the group" in the console does.
        Assert.IsType<TelemetryBindingRemoved>(
            (await bindings.RemoveAsync(
                new RemoveTelemetryBindingCommand(
                    Data.TenantId,
                    chosen.ResourceType,
                    chosen.ResourceId,
                    [new ResourceVersion(chosen.Id, chosen.Revision)]),
                default)).Value);
        await AssertAppliedAsync(files);
        Assert.IsType<DestinationDelivery>((await BindingAsync()).Delivery);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plan_does_not_reach_a_choice_that_was_made_after_it(bool replaced)
    {
        var service = await ApplyServiceAsync();
        ManifestFile[] files;
        if (replaced)
        {
            files = WithSpec(
                await ApplyTelemetryAsync(),
                BindingFile,
                "service: { kind: WebService, name: demo-api }",
                "optOut: true");
            Assert.Equal(1, (await BindingAsync()).Revision);
        }
        else
        {
            files = ReadExample("telemetry");
            await Apply(files);
            await SupplyTelemetryAsync("authorization");
        }

        // It starts at revision 1, as the choice that the plan knows.
        var newer = UserBinding(service, new OptedOutDelivery());
        Assert.Equal(1, newer.Revision);
        _bindingResults.Clear();
        _afterBindingPlan = async () =>
        {
            await Bindings.DeleteManyAsync(item => item.TenantId == Data.TenantId);
            await Bindings.InsertOneAsync(newer);
        };

        Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);

        Assert.Null(_afterBindingPlan);
        Assert.IsType<DeclarationPreconditionsChanged>(_bindingResults[0].Failure);
        Assert.DoesNotContain(_bindingResults, result => result.Applied);
        Assert.Equal((newer.Id, 1L), await IdentityAsync());

        async Task<(string, long)> IdentityAsync()
        {
            var current = await BindingAsync();
            return (current.Id, current.Revision);
        }
    }

    [Fact]
    public async Task A_confirmed_removal_deletes_the_binding_before_its_destination()
    {
        var service = await ApplyServiceAsync();
        await ApplyTelemetryAsync();
        var destination = await DestinationAsync();

        var run = await ConfirmRemovalAsync([], "remove");

        Assert.IsType<GitRunFinished>(run.State);
        Assert.Equal(0, await Bindings.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Destinations.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Inventory.CountDocumentsAsync(item => item.SourceId == source));
        var removals = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, destination.Id))
            .Concat(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, service.Id))
            .Where(record =>
                record.ActionId is "pole/telemetry-destination.deleted" or "pole/telemetry-binding.removed")
            .DistinctBy(record => record.Id)
            .OrderBy(record => record.OccurredAtUtc)
            .ToList();
        Assert.Equal(
            ["pole/telemetry-binding.removed", "pole/telemetry-destination.deleted"],
            removals.Select(record => record.ActionId));
        Assert.All(
            removals,
            record => Assert.Equal(source, Assert.IsType<AutomationAuditActorRecord>(record.Actor).SourceId));
    }

    [Fact]
    public async Task Removing_only_the_binding_keeps_the_destination_and_its_grant()
    {
        await ApplyServiceAsync();
        var files = await ApplyTelemetryAsync();
        var destination = await DestinationAsync();

        var run = await ConfirmRemovalAsync(files.Where(file => file.Path != BindingFile).ToArray(), "unbind");

        Assert.IsType<GitRunFinished>(run.State);
        Assert.Equal(0, await Bindings.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal((destination.Id, destination.Revision), await IdentityAsync());
        Assert.Single((await TelemetrySecretAsync()).Bindings);

        async Task<(string, long)> IdentityAsync()
        {
            var current = await DestinationAsync();
            return (current.Id, current.Revision);
        }
    }

    [Fact]
    public async Task A_destination_is_adopted_together_with_the_grant_that_the_API_gave_it()
    {
        await ApplyServiceAsync();
        var files = await ApplyTelemetryAsync();
        var destination = await DestinationAsync();
        var binding = await BindingAsync();
        var managed = await Inventory.Find(item => item.SourceId == source).ToListAsync();
        // No source manages the resources any more, and the grant has no manifest name, as after an API request.
        await Inventory.DeleteManyAsync(item => item.SourceId == source);
        var secret = await TelemetrySecretAsync();
        var grant = Assert.Single(secret.Bindings);
        await Secrets.ReplaceOneAsync(
            item => item.Id == secret.Id,
            secret with { Bindings = [grant with { Name = grant.Id }] });

        var run = await ConfirmLifecycleAsync(
            files,
            "adopt",
            new GitPreviewAdoption(
                [.. managed.Select(item => new GitResourceIdentity(item.Kind, item.Name, item.ResourceId))]));

        Assert.IsType<GitRunFinished>(run.State);
        Assert.Equal(managed.Count, await Inventory.CountDocumentsAsync(item => item.SourceId == source));
        Assert.Equal(destination.Id, (await DestinationAsync()).Id);
        Assert.Equal(destination.Revision, (await DestinationAsync()).Revision);
        Assert.Equal(binding, await BindingAsync());
        Assert.Equal("vendor-access", Assert.Single((await TelemetrySecretAsync()).Bindings).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_destination_that_something_outside_the_repository_uses_cannot_be_removed(bool groupDefault)
    {
        var service = await ApplyServiceAsync();
        var files = ReadExample("telemetry").Where(file => file.Path != BindingFile).ToArray();
        await Apply(files);
        await SupplyTelemetryAsync("authorization");
        await AssertAppliedAsync(files);
        var delivery = DestinationDelivery.Create(
            (await DestinationAsync()).Id,
            new TelemetrySignals(true, false, false));
        if (groupDefault)
            await Fixture.Database
                .GetCollection<TelemetryGroupDefault>("TelemetryGroupDefaults")
                .InsertOneAsync(
                    TelemetryBindingFactory.CreateGroupDefault(
                        Data.TenantId,
                        service.ResourceGroupId,
                        delivery,
                        new TelemetryBindingFactory.CreateOptions(Id(), DateTime.UtcNow)));
        else
            await Bindings.InsertOneAsync(UserBinding(service, delivery));

        var owner
            = (await Services.GetRequiredService<GitRepositorySources>().LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, [], "remove");
        var preview = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default);

        Assert.IsType<GitLifecycleDependencyRetained>(Assert.IsType<GitPreviewRejected>(preview.Value).Failure);
    }

    [Theory]
    [InlineData(
        DestinationFile,
        "endpoint: https://otlp.example",
        "endpoint: http://otlp.example",
        "spec.external.tls")]
    [InlineData(DestinationFile, "protocol: Grpc", "protocol: 0", "")]
    [InlineData(DestinationFile, "name: Authorization", "name: content-type", "spec.external.headers")]
    [InlineData(
        DestinationFile,
        "protocol: Grpc",
        "protocol: Grpc\n    tls: { mode: CustomCa }",
        "spec.external.tls.certificate")]
    [InlineData(
        DestinationFile,
        "endpoint: https://otlp.example",
        "endpoint: http://otlp.example\n    tls: { mode: Insecure }",
        "spec.external.headers")]
    [InlineData(BindingFile, "kind: WebService", "kind: Secret", "spec.service")]
    [InlineData(BindingFile, "destination: vendor", "destination: vendor\n  optOut: true", "spec.destination")]
    [InlineData(
        BindingFile,
        "logs: true, metrics: true, traces: true",
        "logs: false, metrics: false, traces: false",
        "spec.signals")]
    public void Invalid_specs_are_rejected_at_their_field(
        string path,
        string valid,
        string invalid,
        string field)
    {
        var files = ReadExample("telemetry")
            .Select(file => file.Path == path ? file with { Content = file.Content.Replace(valid, invalid) } : file)
            .ToArray();
        Assert.Contains(files, file => file.Content.Contains(invalid, StringComparison.Ordinal));

        var snapshot = Services.GetRequiredService<ManifestCompiler>().Compile(files);

        Assert.False(snapshot.Valid);
        Assert.Contains(snapshot.Diagnostics, item => item.File == path && (field == "" || item.Field == field));
    }

    [Fact]
    public async Task A_destination_without_a_grant_blocks_and_its_service_is_not_bound()
    {
        await ApplyServiceAsync();
        var files = ReadExample("telemetry").Where(file => file.Path != GrantFile).ToArray();
        await Apply(files);
        await SupplyTelemetryAsync("authorization");

        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);

        Assert.Contains("telemetry-secret-access-unavailable", await DiagnosticsAsync());
        Assert.Empty((await TelemetrySecretAsync()).Bindings);
        Assert.Equal(0, await Bindings.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
    }

    [Fact]
    public async Task Moving_a_destination_to_another_group_replaces_it_and_its_binding()
    {
        var service = await ApplyServiceAsync();
        ManifestFile[] files =
        [
            .. WithSpec(
                    ReadExample("telemetry"),
                    DestinationFile,
                    "resourceGroup: observability",
                    "external: { endpoint: http://collector.example, protocol: HttpProtobuf, tls: { mode: Insecure } }")
                .Where(file => file.Path is DestinationFile or BindingFile or GroupFile),
        ];
        files =
        [
            .. files,
            new ManifestFile(
                "manifests/other.yaml",
                files.Single(file => file.Path == GroupFile).Content.Replace("name: observability", "name: other")),
        ];
        await AssertAppliedAsync(files);
        var destination = await DestinationAsync();
        var binding = await BindingAsync();

        var run = await ConfirmRemovalAsync(
            files.Select(file => file.Path == DestinationFile
                    ? file with
                    {
                        Content = file.Content.Replace("resourceGroup: observability", "resourceGroup: other")
                    }
                    : file)
                .ToArray(),
            "move");

        Assert.IsType<GitRunFinished>(run.State);
        var moved = await DestinationAsync();
        var rebound = await BindingAsync();
        Assert.NotEqual(destination.Id, moved.Id);
        Assert.NotEqual(destination.ResourceGroupId, moved.ResourceGroupId);
        Assert.NotEqual(binding.Id, rebound.Id);
        Assert.Equal((service.Id, "demo-api-telemetry"), (rebound.ResourceId, rebound.DeclarationName));
        Assert.Equal(moved.Id, Assert.IsType<DestinationDelivery>(rebound.Delivery).DestinationId);
    }

    [Fact]
    public void A_grant_of_other_keys_and_a_second_binding_of_a_service_are_rejected_before_any_change()
    {
        var files = ReadExample("telemetry");
        var compiler = Services.GetRequiredService<ManifestCompiler>();

        var otherKey = files.Select(file => file.Path == GrantFile
                ? file with { Content = file.Content.Replace("{ authorization: authorization }", "{ other: other }") }
                : file)
            .ToArray();
        Assert.Contains(
            compiler.Compile(otherKey).Diagnostics,
            item => item is { Code: "ContradictoryAccessKeys", Field: "spec.external.headers" });
        var duplicate = files.Single(file => file.Path == BindingFile);
        var second = duplicate with
        {
            Path = "manifests/second.yaml", Content = duplicate.Content.Replace("demo-api-telemetry", "second"),
        };
        Assert.Contains(compiler.Compile([.. files, second]).Diagnostics, item => item.Code == "DuplicateRelationship");
    }

    private async Task<WebService> ApplyServiceAsync()
    {
        var services = Id();
        await Apply(sourceId: services);
        await Supply("value");
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(sourceId: services)).Status);
        return await Service();
    }

    private async Task<ManifestFile[]> ApplyTelemetryAsync()
    {
        var files = ReadExample("telemetry");
        await Apply(files);
        await SupplyTelemetryAsync("authorization");
        await AssertAppliedAsync(files);
        return files;
    }

    private async Task SupplyTelemetryAsync(params string[] keys)
    {
        var secret = await TelemetrySecretAsync();
        var result = await new SecretUserCommands(Services, Data.User).SupplyAsync(
            Data.TenantId,
            secret.Id,
            secret.CurrentVersion,
            keys.ToDictionary(key => key, _ => "test-value"));
        Assert.IsType<Secret>(result);
    }

    private async Task AssertAppliedAsync(ManifestFile[] files)
    {
        var applied = await Apply(files);
        Assert.True(
            applied.Status == RepositoryPipelineStatus.ConfigurationApplied,
            $"{applied.Status}: {string.Join(", ", await DiagnosticsAsync())}");
    }

    private async Task<string[]> DiagnosticsAsync() =>
    [
        .. (await Pipeline.LatestAsync(source)).Diagnostics.Select(item => item.Code).Distinct()
    ];

    private Task<Secret> TelemetrySecretAsync() => Secrets
        .Find(item => item.TenantId == Data.TenantId && item.Name == "otlp-credentials")
        .SingleAsync();

    private Task<TelemetryDestination> DestinationAsync() =>
        Destinations.Find(item => item.TenantId == Data.TenantId).SingleAsync();

    private Task<TelemetryBinding> BindingAsync() =>
        Bindings.Find(item => item.TenantId == Data.TenantId).SingleAsync();

    private TelemetryBinding UserBinding(WebService service, TelemetryDelivery delivery) =>
        TelemetryBindingFactory.Create(
            new TelemetryBindingFactory.Resource(
                Data.TenantId,
                service.ResourceGroupId,
                WebServiceResourceDeployment.ResourceType.Value,
                service.Id),
            delivery,
            null,
            new TelemetryBindingFactory.CreateOptions(Id(), DateTime.UtcNow));

    private static ManifestFile[] WithSpec(
        ManifestFile[] files,
        string path,
        params string[] fields) => files.Select(file => file.Path == path
            ? file with
            {
                Content = file.Content[..file.Content.IndexOf("spec:", StringComparison.Ordinal)] + "spec:\n  " +
                string.Join("\n  ", fields) + "\n",
            }
            : file)
        .ToArray();
}
