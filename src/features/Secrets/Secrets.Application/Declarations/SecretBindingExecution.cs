// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Declarations;

/// <summary>Sends the command of a declared binding with the IDs that Git accepted for the names.</summary>
internal sealed class SecretBindingExecution(
    IMongoCollection<Secret> secrets,
    SecretBindingConsumerCatalog consumers,
    IGitOpsMutations git,
    IGitOperationCommands commands,
    IMediator mediator,
    MongoRunTransaction transactions
)
{
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) => commands.RunAsync(
        operation,
        token => SendAsync(operation, token),
        ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct)
    {
        var spec = DeclarationJson.Read<SecretBindingDeclaration>(operation.Declaration.Spec);
        var read = await transactions.InvokeOutcomeAsync<ReadAcceptedBindingOutcome>(
            async (tx, token) => tx.Commit(await ReadAcceptedAsync(operation, spec, tx.Session, token)),
            ct);
        if (read is SecretBindingDeclarationRejected rejected)
            return new GitOperationResult(operation.ResourceId, rejected);
        var accepted = (AcceptedBindingDeclaration)read.Value;

        var keyMappings = spec.KeyMappings.ToImmutableDictionary(StringComparer.Ordinal);
        IMediatorRequest<SecretCommandOutcome> command = accepted.Exists
            ? new ConfigureSecretBinding(
                operation.Context.TenantId,
                spec.Secret,
                operation.Declaration.Address.Name,
                keyMappings,
                Accepted: new AcceptedSecretBindingConfiguration(accepted.SecretId, operation.ResourceId))
            : new BindSecret(
                operation.Context.TenantId,
                spec.Secret,
                operation.Declaration.Address.Name,
                new ResourceReference(spec.Consumer.Kind, spec.Consumer.Name),
                keyMappings,
                spec.Usage,
                Accepted: new AcceptedSecretBinding(operation.ResourceId, accepted.SecretId, accepted.Consumer));
        return SecretGitResults.OfBinding(operation, await mediator.Send(command, ct));
    }

    private async Task<ReadAcceptedBindingOutcome> ReadAcceptedAsync(
        GitOperation operation,
        SecretBindingDeclaration spec,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var secretId = await ResolveAsync(operation, new ResourceAddress("Secret", spec.Secret), session, ct);
        var consumerId = await ResolveAsync(operation, spec.Consumer, session, ct);
        if (secretId is null || consumerId is null)
            return new SecretBindingDeclarationRejected(SecretBindingDeclarationError.BindingPrerequisiteUnavailable);

        var secret = await secrets.Find(session, SecretFilters.Identity(operation.Context.TenantId, secretId))
            .FirstOrDefaultAsync(ct);
        if (secret is null)
            return new SecretBindingDeclarationRejected(SecretBindingDeclarationError.SecretUnavailable);

        var consumer = new AuthorizedResource(consumers.Get(spec.Consumer.Kind).ResourceType.Value, consumerId);
        var binding = secret.Bindings.SingleOrDefault(item => item.Id == operation.ResourceId);
        // The consumer, the purpose and a chosen name never change, so the command does not repeat them for a binding
        // that exists.
        return binding is null || (binding.Usage == spec.Usage && binding.Name == operation.Declaration.Address.Name &&
            binding.Consumer == new SecretConsumerIdentity(consumer.ResourceTypeName, consumer.ResourceId))
            ? new AcceptedBindingDeclaration(secretId, consumer, binding is not null)
            : new SecretBindingDeclarationRejected(SecretBindingDeclarationError.ImmutableBindingChange);
    }

    private Task<string?> ResolveAsync(
        GitOperation operation,
        ResourceAddress address,
        IClientSessionHandle session,
        CancellationToken ct) => git.ResolveAcceptedAsync(
        new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, address),
        session,
        ct);
}

internal sealed record AcceptedBindingDeclaration(
    string SecretId,
    AuthorizedResource Consumer,
    bool Exists
);

internal union ReadAcceptedBindingOutcome(AcceptedBindingDeclaration, SecretBindingDeclarationRejected);
