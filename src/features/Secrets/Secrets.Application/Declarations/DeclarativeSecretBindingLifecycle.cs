// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.References;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Declarations;

internal sealed class SecretBindingLifecycle(
    IMongoCollection<Secret> secrets,
    IMediator mediator
)
{
    private const string Kind = "SecretBinding";

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var secret = await secrets.Find(
                session,
                SecretFilters.DeclarationBindingId(request.TenantId, request.Resource.ResourceId))
            .FirstOrDefaultAsync(ct);
        var binding = secret?.Bindings.SingleOrDefault(item => item.Id == request.Resource.ResourceId);
        if (secret is null || binding is null)
            return new GitLifecycleResourceAbsent();
        // A binding with a generated name has a concrete ID before it is adopted under the name of a manifest.
        if (request.Resource.Address.Kind != Kind || !binding.CanBeNamed(request.Resource.Address.Name))
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());
        if (secret.Management is ProviderManagedSecret owner && owner.BindingId == binding.Id)
            return new DeclarationReadBlocked(new GitLifecycleUnsupported());

        return new GitLifecycleResourceSnapshot(
            request.Resource,
            new DeclarationVersionToken(SecretPlanningFence.Versions(secret)),
            GitLifecyclePresence.Active,
            GitLifecycleProtection.ConfigurationOnly,
            GitLifecycleVersionSemantics.ObservedDocuments);
    }

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var read = await ReadLifecycleAsync(
            new ReadLifecycleResourceRequest(request.Authority.TenantId, request.Resource),
            session,
            ct);
        if (read is GitLifecycleResourceAbsent)
            return new GitLifecycleResourceRemoved();
        if (read is DeclarationReadBlocked blocked)
            return blocked;
        if (!SecretLifecycleVersions.Same(((GitLifecycleResourceSnapshot)read.Value).Version, request.Expected))
            return new DeclarationPreconditionsChanged();

        var secret = await secrets.Find(
                session,
                SecretFilters.DeclarationBindingId(request.Authority.TenantId, request.Resource.ResourceId))
            .SingleAsync(ct);
        var binding = secret.Bindings.Single(item => item.Id == request.Resource.ResourceId);
        if (binding.Name != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        return await mediator.Send(
                new RemoveSecretBinding(
                    request.Authority.TenantId,
                    secret.Name,
                    binding.Name,
                    Accepted: new AcceptedSecretBindingRemoval(
                        binding.Id,
                        new AcceptedSecretVersion(secret.Id, secret.Revision, secret.ReferenceFence))),
                ct) switch
            {
                SecretCommandOutcome outcome => outcome switch
                {
                    SecretSaved => new GitLifecycleResourceRemoved(),
                    SecretCommandError error => SecretGitResults.RemovalRefused(error),
                },
                // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                PipelineRejected => new DeclarationReadBlocked(new GitLifecycleUnsupported()),
            };
    }
}
