// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Primitives;
using Pole.Features.WebServices.Application;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A user and a declaration change a Secret in the same way, or are refused for the same reason.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SecretCommandTests(
    MongoReplicaSetFixture fixture
) : SecretCommandTestBase(fixture)
{
    private Func<GitOperation, Task>? _afterPlan;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        var commands = services.Last(item => item.ServiceType == typeof(IGitOperationCommands)).ImplementationFactory!;
        services.Replace(
            ServiceDescriptor.Scoped<IGitOperationCommands>(provider => new CommandsAfterPlan(
                (IGitOperationCommands)commands(provider),
                operation => _afterPlan?.Invoke(operation) ?? Task.CompletedTask)));
    }

    [Fact]
    public async Task Creation_ends_in_the_same_state()
    {
        await ApplyAsync(Declaration());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));

        await AssertSameStateAsync();
        Assert.Equal(Secret.MetadataOnlyVersion, (await SecretAsync(Requested)).CurrentVersion);
    }

    [Fact]
    public async Task Configuration_ends_in_the_same_state()
    {
        await ApplyAsync(Declaration());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));

        await ApplyAsync(
            [
                .. ConsumerManifests(), SecretManifest($"{Key}, USER", "mail"), BindingManifest("{ USER: MAIL_USER }"),
            ],
            "changed");
        Saved(await SendAsync(new ConfigureSecret(Data.TenantId, Requested, " mail ", ["USER", Key])));
        Saved(await SendAsync(Mapping(("USER", "MAIL_USER"))));

        await AssertSameStateAsync();
        var secret = await SecretAsync(Requested);
        Assert.Equal("mail", secret.Purpose);
        Assert.Equal([Key, "USER"], secret.KeyNames.ToArray());
        Assert.Equal("MAIL_USER", Assert.Single(secret.Bindings).KeyMappings["USER"]);
    }

    [Fact]
    public async Task Removal_ends_in_the_same_state()
    {
        await ApplyAsync(Declaration());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        foreach (var name in new[] { Declared, Requested })
            Saved(await SendAsync(await SupplyingAsync(name, Values((Key, "value")))));
        var ids = new[] { (await SecretAsync(Declared)).Id, (await SecretAsync(Requested)).Id };

        await RunRemovalAsync(ConsumerManifests());
        Saved(await SendAsync(new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested))));
        Saved(await SendAsync(new DeleteSecret(Data.TenantId, Requested)));

        Assert.Equal(0, await Secrets.CountDocumentsAsync(FilterDefinition<Secret>.Empty));
        foreach (var (collection, field) in new[]
                 {
                     ("SecretVersions", "SecretId"), ("ResourceRegistrations", "ResourceId"),
                 })
            Assert.Equal(
                0,
                await Fixture.Database
                    .GetCollection<BsonDocument>(collection)
                    .CountDocumentsAsync(
                        Builders<BsonDocument>.Filter.In(
                            field,
                            ids.SelectMany(id => new BsonValue[] { id, ObjectId.Parse(id) }))));
        var histories = new List<string[]>();
        foreach (var id in ids)
            histories.Add(
                (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id)).Select(item => item.ActionId)
                .ToArray());
        Assert.Equal(histories[0], histories[1]);
        Assert.Equal(["pole/secret.detached", "pole/secret.deleted"], histories[0][^2..]);
    }

    [Fact]
    public async Task An_unchanged_configuration_writes_nothing()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        var before = await CountsAsync();
        var secret = await SecretAsync(Requested);

        Assert.Equal(
            new SecretSaved(secret.Id, secret.Revision, Changed: false),
            Saved(await SendAsync(new ConfigureSecret(Data.TenantId, Requested, "", [Key]))));
        Assert.Equal(new SecretSaved(secret.Id, secret.Revision, Changed: false), Saved(await SendAsync(Mapping())));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_taken_secret_name_is_refused()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        Assert.IsType<SecretNameAlreadyExists>(Refused(await SendAsync(Creation(Declared))));
        await AssertBlockedAsync(
            await Apply([.. ConsumerManifests(), SecretManifest()]),
            nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>The name is unique in the tenant, also between the bindings of two Secrets.</summary>
    [Fact]
    public async Task A_taken_binding_name_is_refused()
    {
        await ApplyAsync([.. ConsumerManifests(), SecretManifest()]);
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Creation("other")));
        Saved(await SendAsync(Binding(name: BindingOf(Declared))));

        Assert.Equal(
            new SecretBindingNameTaken(BindingOf(Declared)),
            Refused(await SendAsync(Binding("other", BindingOf(Declared)))));
        Assert.Contains(nameof(DeclarationAdoptionRequired), await BindingBlockersAsync());

        Assert.Empty((await SecretAsync("other")).Bindings);
        Assert.Empty((await SecretAsync(Declared)).Bindings);
    }

    /// <summary>Git notices that its plan is outdated, plans again and finds the binding of the user.</summary>
    [Fact]
    public async Task Git_does_not_take_a_binding_name_that_a_user_took_after_the_plan()
    {
        await ApplyAsync([.. ConsumerManifests(), SecretManifest()]);
        Saved(await SendAsync(Creation()));
        Interruption.AfterAuthorization = async request =>
        {
            if (request is not BindSecret)
                return;
            Interruption.AfterAuthorization = null;
            Saved(await SendAsync(Binding(name: BindingOf(Declared))));
        };

        Assert.Contains(nameof(DeclarationAdoptionRequired), await BindingBlockersAsync());

        Assert.Empty((await SecretAsync(Declared)).Bindings);
        Assert.Single((await SecretAsync(Requested)).Bindings);
    }

    /// <summary>The unique index decides, and the loser gets the normal refusal instead of a database error.</summary>
    [Fact]
    public async Task Two_users_who_take_a_binding_name_at_once_get_it_once()
    {
        await ApplyAsync(ConsumerManifests());
        string[] secrets = [Requested, "second", "third", "fourth"];
        foreach (var secret in secrets)
            Saved(await SendAsync(Creation(secret)));

        var results = await Task.WhenAll(secrets.Select(secret => SendAsync(Binding(secret, "shared-access"))));

        Assert.Single(results, result => result.Value is SecretCommandOutcome { Value: SecretSaved });
        Assert.All(
            results.Where(result => result.Value is not SecretCommandOutcome { Value: SecretSaved }),
            result => Assert.Equal(new SecretBindingNameTaken("shared-access"), Refused(result)));
        var stored = await Secrets.Find(FilterDefinition<Secret>.Empty).ToListAsync();
        Assert.Single(stored.SelectMany(secret => secret.Bindings));
    }

    [Fact]
    public async Task A_consumer_is_bound_to_a_secret_once()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));

        Assert.IsType<SecretBindingConsumerConflict>(Refused(await SendAsync(Binding(name: "another-access"))));
        Assert.IsType<UnknownSecretBindingKeys>(Refused(await SendAsync(Mapping(("MISSING", "NAME")))));
        Assert.IsType<SecretConsumerUnsupported>(
            Refused(await SendAsync(Binding() with { Consumer = new ResourceReference("Secret", Requested) })));
        Assert.Single((await SecretAsync(Requested)).Bindings);
    }

    /// <summary>The Secret and the service are in one group, so only the scope keeps them apart.</summary>
    [Fact]
    public async Task Git_does_not_bind_a_consumer_of_another_scope()
    {
        var files = ConsumerManifests()
            .Append(
                new ManifestFile(
                    "scope.yaml",
                    $$"""
                      apiVersion: gitops.vpole.cloud/v1alpha1
                      kind: IsolationScope
                      metadata: {name: restricted}
                      spec: {resourceGroup: {{Group}}}
                      """))
            .ToArray();
        await ApplyAsync(files);
        Saved(await SendAsync(Creation() with { IsolationScope = "restricted" }));

        Assert.Equal(
            "BindingScopeUnavailable",
            Assert.Single(await BindingBlockersAsync([.. files, BindingManifest(secret: Requested)])));

        Assert.Empty((await SecretAsync(Requested)).Bindings);
    }

    [Fact]
    public async Task A_secret_with_a_binding_is_not_deleted()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));

        Assert.IsType<SecretBindingsRemain>(Refused(await SendAsync(new DeleteSecret(Data.TenantId, Requested))));

        Assert.Single((await SecretAsync(Requested)).Bindings);
    }

    /// <summary>Validation runs before authorization, which reads both references.</summary>
    [Fact]
    public async Task An_incomplete_request_is_refused_before_any_lookup()
    {
        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Creation("Mailer"),
                     Creation() with { Keys = null! },
                     Binding() with { Consumer = null! },
                     Binding() with { Consumer = new ResourceReference("WebService", "demo\0api") },
                     Binding() with { KeyMappings = null! },
                     new ConfigureSecret(Data.TenantId, "missing", null!, [Key]),
                 })
            Assert.IsType<RequestValidationRejected>(Rejection(await SendAsync(command)));
        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task Another_version_than_the_one_a_user_saw_is_refused()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        Saved(await SendAsync(Creation("other")));
        var current = await SecretAsync(Requested);
        var before = await CountsAsync();

        foreach (var stale in new[]
                 {
                     new ResourceVersion(current.Id, current.Revision - 1),
                     new ResourceVersion(Id(), current.Revision),
                 })
        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     new ConfigureSecret(Data.TenantId, Requested, "mail", [Key], [stale]),
                     new SupplySecretValues(Data.TenantId, Requested, Values((Key, "value")), [stale]),
                     new DeleteSecret(Data.TenantId, Requested, [stale]),
                     Binding() with { ExpectedVersions = [stale] },
                     Mapping((Key, "TOKEN")) with { ExpectedVersions = [stale] },
                     new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested), [stale]),
                 })
            Assert.Equal(new SecretRevisionChanged(current.Id), Refused(await SendAsync(command)));

        Assert.Equal(before, await CountsAsync());
        Saved(
            await SendAsync(
                new RemoveSecretBinding(
                    Data.TenantId,
                    Requested,
                    BindingOf(Requested),
                    [await VersionAsync(Requested)])));
    }

    [Fact]
    public async Task A_user_cannot_change_what_Git_owns()
    {
        await ApplyAsync(Declaration());
        var before = await CountsAsync();
        var secret = await SecretAsync(Declared);
        var accepted = new AcceptedSecretVersion(secret.Id, secret.Revision, secret.ReferenceFence);

        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     new ConfigureSecret(Data.TenantId, Declared, "mine", [Key]),
                     new DeleteSecret(Data.TenantId, Declared),
                     new DeleteSecret(Data.TenantId, Declared, Accepted: accepted),
                     Mapping((Key, "TOKEN")) with { Secret = Declared, Name = BindingOf(Declared) },
                     new RemoveSecretBinding(Data.TenantId, Declared, BindingOf(Declared)),
                 })
            Assert.IsType<SecretGitOwned>(Refused(await SendAsync(command)));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Provider_credentials_are_changed_only_by_their_provider()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation(values: Values((Key, "value")))));
        Saved(await SendAsync(Binding()));
        var secret = await SecretAsync(Requested);
        await Secrets.ReplaceOneAsync(
            item => item.Id == secret.Id,
            secret with
            {
                Management = new ProviderManagedSecret(
                    "pole/postgres",
                    Id(),
                    "admin",
                    Assert.Single(secret.Bindings).Id,
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable),
            });
        var before = await CountsAsync();

        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     new ConfigureSecret(Data.TenantId, Requested, "mine", [Key]),
                     await SupplyingAsync(Requested, Values((Key, "mine"))),
                     new DeleteSecret(Data.TenantId, Requested),
                     new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)),
                 })
            Assert.IsType<SecretManagedByProvider>(Refused(await SendAsync(command)));
        Assert.IsType<SecretManagedByProvider>(
            Refused(await SendAsync(Mapping((Key, "TOKEN")), RoleIn(secret, TenantRole.Admin))));

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>
    ///     Other keys for an existing consumer share the credential as much as a new binding does. The permission belongs to
    ///     the command, so fewer or the same keys need it too. Only the removal, which takes the credential away, does not.
    /// </summary>
    [Fact]
    public async Task Only_an_administrator_changes_the_keys_that_a_consumer_gets_from_a_provider_credential()
    {
        await ApplyAsync(ConsumerManifests());
        var secret = await ProviderCredentialAsync();
        Saved(
            await SendAsync(
                Binding() with { KeyMappings = Mapping((Key, Key), ("USER", "USER")).KeyMappings },
                RoleIn(secret, TenantRole.Admin)));
        var before = await CountsAsync();

        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Mapping(), Mapping((Key, Key)), Mapping((Key, Key), ("USER", "USER")), Binding(name: "copy"),
                 })
            Assert.Equal(
                SecretsPermissions.ManagedBindingsWrite,
                Assert.IsType<TenantPermissionRequired>(
                        Rejection(await SendAsync(command, RoleIn(secret, TenantRole.Member))))
                    .Permission);
        Assert.Equal(before, await CountsAsync());

        Saved(await SendAsync(Mapping(), RoleIn(secret, TenantRole.Admin)));
        Assert.Empty(Assert.Single((await SecretAsync(Requested)).Bindings).KeyMappings);
        Saved(
            await SendAsync(
                new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)),
                RoleIn(secret, TenantRole.Member)));
    }

    /// <summary>Git has no role. What its source may change was approved with the source and its plan.</summary>
    [Fact]
    public async Task Git_changes_the_keys_of_its_own_binding_to_a_provider_credential()
    {
        await ApplyAsync(ConsumerManifests());
        await ProviderCredentialAsync();

        foreach (var (mappings, keys) in new[]
                 {
                     ($"{{ {Key}: {Key} }}", new[] { Key }),
                     ($"{{ {Key}: {Key}, USER: USER }}", [Key, "USER"]),
                     ("{ USER: USER }", ["USER"]),
                 })
        {
            await ApplyAsync([.. ConsumerManifests(), BindingManifest(mappings, secret: Requested)], mappings);

            var binding = Assert.Single((await SecretAsync(Requested)).Bindings);
            Assert.Equal(BindingOf(Declared), binding.Name);
            Assert.Equal(keys, binding.KeyMappings.Keys.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>
    ///     The binding changes after the plan and keeps its version. The command names neither its consumer nor its purpose,
    ///     so the checks of the plan, repeated in the command's transaction, must refuse it.
    /// </summary>
    [Theory]
    [InlineData(true, nameof(DeclarationReplacementRequired))]
    [InlineData(false, "ImmutableBindingChange")]
    public async Task Git_does_not_change_the_consumer_or_the_purpose_of_a_binding(bool consumer, string blocker)
    {
        await ApplyAsync(Declaration());
        var secret = await SecretAsync(Declared);
        var binding = Assert.Single(secret.Bindings);
        var changed = consumer
            ? binding with { Consumer = binding.Consumer with { ResourceId = Id() } }
            : binding with { Usage = SecretBindingUsage.Bootstrap };
        _afterPlan = async operation =>
        {
            if (operation.ResourceId != binding.Id)
                return;
            _afterPlan = null;
            await Secrets.ReplaceOneAsync(item => item.Id == secret.Id, secret with { Bindings = [changed] });
        };

        Assert.Contains(
            blocker,
            await BindingBlockersAsync(
                [.. ConsumerManifests(), SecretManifest(), BindingManifest($"{{ {Key}: TOKEN }}")]));

        Assert.Null(_afterPlan);
        var stored = Assert.Single((await SecretAsync(Declared)).Bindings);
        Assert.Equal((changed.Consumer, changed.Usage), (stored.Consumer, stored.Usage));
        Assert.Empty(stored.KeyMappings);
    }

    [Theory]
    [InlineData(TenantRole.Viewer, TenantRole.Member, SecretsPermissions.Write)]
    [InlineData(TenantRole.Member, TenantRole.Viewer, WebServicesPermissions.Write)]
    [InlineData(TenantRole.Member, TenantRole.Member, null)]
    public async Task A_user_needs_the_permission_for_the_secret_and_for_the_consumer(
        TenantRole secretRole,
        TenantRole consumerRole,
        string? missing)
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        // The consumer moves to a group of its own, so that the roles for the two can differ.
        var service = await Service();
        var group = Id();
        await WebServices.ReplaceOneAsync(item => item.Id == service.Id, service with { ResourceGroupId = group });
        var secret = await SecretAsync(Requested);
        var roles = new ResourceGroupRoles(
            new Dictionary<string, TenantRole> { [secret.ResourceGroupId] = secretRole, [group] = consumerRole });

        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Binding(name: "another-access"),
                     Mapping(),
                     new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)),
                 })
        {
            var result = await SendAsync(command, roles);
            if (missing is null)
                Assert.IsNotType<PipelineRejected>(result.Value);
            else
                Assert.Equal(missing, Assert.IsType<TenantPermissionRequired>(Rejection(result)).Permission);
        }

        Assert.Equal(missing is null ? 0 : 1, (await SecretAsync(Requested)).Bindings.Length);
    }

    /// <summary>Another Secret takes the name between the check of the role and the handler.</summary>
    [Fact]
    public async Task A_command_changes_the_secret_that_was_authorized_and_not_the_one_with_its_name_now()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        var authorized = await SecretAsync(Requested);
        var successor = authorized with { Id = Id(), Purpose = "successor" };
        Interruption.AfterAuthorization = async _ =>
        {
            Interruption.AfterAuthorization = null;
            await Secrets.DeleteOneAsync(item => item.Id == authorized.Id);
            await Secrets.InsertOneAsync(successor);
        };

        Assert.Equal(
            new SecretNameNotFound(Requested),
            Refused(await SendAsync(new DeleteSecret(Data.TenantId, Requested))));

        Assert.Equal(successor.Id, (await SecretAsync(Requested)).Id);
    }

    [Fact]
    public async Task A_command_changes_the_binding_that_was_authorized_and_not_the_one_with_its_name_now()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        var secret = await SecretAsync(Requested);
        var successor = Assert.Single(secret.Bindings) with { Id = Id() };
        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Mapping((Key, "TOKEN")),
                     new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)),
                 })
        {
            await Secrets.ReplaceOneAsync(item => item.Id == secret.Id, secret);
            Interruption.AfterAuthorization = async _ =>
            {
                Interruption.AfterAuthorization = null;
                await Secrets.ReplaceOneAsync(item => item.Id == secret.Id, secret with { Bindings = [successor] });
            };

            Assert.Equal(new SecretBindingNameNotFound(BindingOf(Requested)), Refused(await SendAsync(command)));

            Assert.Equal(successor.Id, Assert.Single((await SecretAsync(Requested)).Bindings).Id);
        }
    }

    [Fact]
    public async Task A_binding_whose_consumer_is_gone_can_still_be_removed()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        await WebServices.DeleteManyAsync(FilterDefinition<Pole.Features.WebServices.Domain.WebService>.Empty);

        Saved(await SendAsync(new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested))));
        Assert.Equal(
            new SecretBindingNameNotFound(BindingOf(Requested)),
            Refused(await SendAsync(new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)))));
    }

    [Fact]
    public async Task A_user_cannot_replace_the_authorized_IDs_with_accepted_ones()
    {
        await ApplyAsync(ConsumerManifests());
        var invented = new AcceptedSecretCreation(Id(), Id(), Id());
        Assert.NotEqual(invented.SecretId, Saved(await SendAsync(Creation() with { Accepted = invented })).SecretId);
        Saved(await SendAsync(Creation("other")));
        var other = await SecretAsync("other");
        var service = await Service();

        Saved(
            await SendAsync(
                Binding() with
                {
                    Accepted = new AcceptedSecretBinding(Id(), other.Id, new AuthorizedResource("pole/function", Id())),
                }));
        Saved(
            await SendAsync(new ConfigureSecret(Data.TenantId, Requested, "mine", [Key], AcceptedSecretId: other.Id)));
        Assert.IsType<SecretUpdateConflict>(
            Refused(
                await SendAsync(
                    new DeleteSecret(
                        Data.TenantId,
                        Requested,
                        Accepted: new AcceptedSecretVersion(other.Id, other.Revision, other.ReferenceFence)))));

        Assert.Equal(other, await SecretAsync("other"), SameDocument);
        var bound = await SecretAsync(Requested);
        Assert.Equal("mine", bound.Purpose);
        Assert.Equal(
            new SecretConsumerIdentity("pole/web-service", service.Id),
            Assert.Single(bound.Bindings).Consumer);
    }

    [Fact]
    public async Task An_automation_actor_without_accepted_IDs_changes_nothing()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Binding()));
        var before = await CountsAsync();

        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Creation("other"),
                     new ConfigureSecret(Data.TenantId, Requested, "automation", [Key]),
                     new DeleteSecret(Data.TenantId, Requested),
                     Binding(name: "another-access"),
                     Mapping((Key, "TOKEN")),
                     new RemoveSecretBinding(Data.TenantId, Requested, BindingOf(Requested)),
                 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(command, new Automation()));

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>Git compares the version of its approved plan, also when only a planning fence moved.</summary>
    [Fact]
    public async Task A_removal_of_a_secret_that_changed_after_the_approval_is_refused()
    {
        await ApplyAsync([.. ConsumerManifests(), SecretManifest()]);
        var current = await SecretAsync(Declared);

        await RunRemovalAsync(
            ConsumerManifests(),
            () => Secrets.UpdateOneAsync(
                item => item.Id == current.Id,
                Builders<Secret>.Update.Inc(item => item.ReferenceFence, 1)));

        Assert.Equal(current.Id, (await SecretAsync(Declared)).Id);
    }

    /// <summary>Applies the declared binding and returns why it was blocked.</summary>
    private async Task<string?[]> BindingBlockersAsync(ManifestFile[]? files = null)
    {
        var result = await Apply(files ?? Declaration(), commit: "binding");
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        return
        [
            .. (await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                .Find(item => item.RunId == result.Context!.RunId && item.Kind == "SecretBinding")
                .ToListAsync()).Select(item => item.Blocker),
        ];
    }

    /// <summary>A shareable credential with two keys, whose provider uses it through a binding that is not shown here.</summary>
    private async Task<Secret> ProviderCredentialAsync()
    {
        Saved(
            await SendAsync(Creation(values: Values((Key, "value"), ("USER", "value"))) with { Keys = [Key, "USER"] }));
        var secret = await SecretAsync(Requested);
        await Secrets.ReplaceOneAsync(
            item => item.Id == secret.Id,
            secret with
            {
                Management = new ProviderManagedSecret(
                    "pole/seaweedfs",
                    Id(),
                    "bucket",
                    Id(),
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable),
            });
        return secret;
    }

    private static ResourceGroupRoles RoleIn(Secret secret, TenantRole role) =>
        new(new Dictionary<string, TenantRole> { [secret.ResourceGroupId] = role });

    private static bool SameDocument(Secret first, Secret second) => first.ToJson() == second.ToJson();

    private ConfigureSecretBinding Mapping(params (string Key, string Name)[] mappings) => new(
        Data.TenantId,
        Requested,
        BindingOf(Requested),
        mappings.ToImmutableDictionary(item => item.Key, item => item.Name));

    private sealed class CommandsAfterPlan(
        IGitOperationCommands inner,
        Func<GitOperation, Task> afterPlan
    ) : IGitOperationCommands
    {
        public async Task<GitOperationResult> RunAsync(
            GitOperation operation,
            Func<CancellationToken, Task<GitOperationResult>> command,
            CancellationToken ct)
        {
            await afterPlan(operation);
            return await inner.RunAsync(operation, command, ct);
        }
    }
}
