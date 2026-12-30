// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Changes Secrets with the commands of the API, each as a user in a scope of its own. Tests know their resources by
///     ID, so this finds the names. A change answers the stored <see cref="Secret" />, a deletion <see cref="SecretSaved" />,
///     and a refusal its reason. Use it where the change itself matters; the API tests cover the requests.
///     A test that runs two changes at the same time prepares both first. Otherwise one change can delete the Secret
///     while the other one still looks for its name.
/// </summary>
internal sealed class SecretUserCommands(
    IServiceProvider services,
    CurrentUser user
)
{
    private readonly IMongoDatabase _database = services.GetRequiredService<IMongoDatabase>();

    private IMongoCollection<Secret> Secrets => _database.GetCollection<Secret>("Secrets");

    public async Task<object?> CreateAsync(
        string tenantId,
        string groupId,
        string scopeId,
        string name,
        Dictionary<string, string> values)
    {
        var group = await _database.GetCollection<ResourceGroup>("ResourceGroups")
            .Find(item => item.Id == groupId)
            .SingleAsync();
        var scope = scopeId == group.DefaultIsolationScopeId
            ? null
            : (await _database.GetCollection<IsolationScope>("IsolationScopes")
                .Find(item => item.Id == scopeId)
                .SingleAsync()).Name;
        return await SendAsync(
            tenantId,
            new CreateSecret(tenantId, name, group.Name, "tests", [.. values.Keys], new SecretValues(values), scope));
    }

    /// <summary>Another <paramref name="expectedVersion" /> than the current one is sent as a version that is gone.</summary>
    public async Task<object?> SupplyAsync(
        string tenantId,
        string secretId,
        long expectedVersion,
        Dictionary<string, string> values) =>
        await (await PrepareSupplyAsync(tenantId, secretId, expectedVersion, values))();

    /// <inheritdoc cref="SupplyAsync" />
    public async Task<Func<Task<object?>>> PrepareSupplyAsync(
        string tenantId,
        string secretId,
        long expectedVersion,
        Dictionary<string, string> values)
    {
        var secret = await FindAsync(secretId);
        var command = new SupplySecretValues(
            tenantId,
            secret.Name,
            new SecretValues(values),
            [new ResourceVersion(secret.Id, secret.CurrentVersion == expectedVersion ? secret.Revision : 0)]);
        return () => SendAsync(tenantId, command);
    }

    public Task<object?> BindAsync(
        string tenantId,
        string secretId,
        string webServiceId,
        params (string Key, string Name)[] mappings) =>
        BindNamedAsync(tenantId, secretId, webServiceId, null, mappings);

    /// <summary>Without a name for the binding, the binding gets a random one.</summary>
    public async Task<object?> BindNamedAsync(
        string tenantId,
        string secretId,
        string webServiceId,
        string? name,
        params (string Key, string Name)[] mappings) =>
        await (await PrepareBindingAsync(tenantId, secretId, webServiceId, name, mappings))();

    /// <inheritdoc cref="BindNamedAsync" />
    public async Task<Func<Task<object?>>> PrepareBindingAsync(
        string tenantId,
        string secretId,
        string webServiceId,
        string? name,
        params (string Key, string Name)[] mappings)
    {
        var service = await _database.GetCollection<WebService>("WebServices")
            .Find(item => item.Id == webServiceId)
            .SingleAsync();
        var command = new BindSecret(
            tenantId,
            (await FindAsync(secretId)).Name,
            name ?? "b" + Guid.NewGuid().ToString("N")[..20],
            new ResourceReference("WebService", service.Name),
            mappings.ToImmutableDictionary(item => item.Key, item => item.Name));
        return () => SendAsync(tenantId, command);
    }

    public async Task<object?> RemoveBindingAsync(
        string tenantId,
        string secretId,
        string bindingId)
    {
        var secret = await FindAsync(secretId);
        return await SendAsync(
            tenantId,
            new RemoveSecretBinding(tenantId, secret.Name, secret.Bindings.Single(item => item.Id == bindingId).Name));
    }

    public async Task<object?> DeleteAsync(string tenantId, string secretId) =>
        await (await PrepareDeletionAsync(tenantId, secretId))();

    public async Task<Func<Task<object?>>> PrepareDeletionAsync(string tenantId, string secretId)
    {
        var command = new DeleteSecret(tenantId, (await FindAsync(secretId)).Name);
        return () => SendAsync(tenantId, command);
    }

    private Task<Secret> FindAsync(string id) => Secrets.Find(item => item.Id == id).SingleAsync();

    private async Task<object?> SendAsync<TCommand>(string tenantId, TCommand command)
        where TCommand : IMediatorRequest<SecretCommandOutcome>
    {
        await using var request = services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(user.UserId, user.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            tenantId,
            "Test tenant",
            TenantRole.Member,
            ResourceGroupRoles.None);
        var result = await request.ServiceProvider
            .GetRequiredService<IMediator>()
            .Send(command, CancellationToken.None);
        return result.Value switch
        {
            PipelineRejected rejected => rejected.Reason,
            SecretCommandOutcome outcome => outcome.Value switch
            {
                SecretSaved saved => await Secrets.Find(item => item.Id == saved.SecretId).FirstOrDefaultAsync() ??
                    (object)saved,
                SecretCommandError error => error.Value,
                var other => other,
            },
            var other => other,
        };
    }
}
