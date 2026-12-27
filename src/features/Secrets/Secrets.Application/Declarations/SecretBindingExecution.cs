// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Declarations;

internal sealed class SecretBindingExecution(
    IMongoCollection<Secret> secrets,
    SecretBindingConsumerCatalog consumers,
    IGitOpsMutations git,
    AdmitResourceScopeReference admitScope,
    AdmitResourceDeploymentReferences admitDeployments,
    StoreSecretChange publish,
    TimeProvider clock,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    AppendTenantAuditRecord appendAuditRecord
)
{
    private ResourceTypeId ConsumerType(SecretBindingDeclaration spec) =>
        consumers.Get(spec.Consumer.Kind).ResourceType;

    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) => git.ExecuteAsync(
        operation,
        async (session, token) =>
        {
            var context = operation.Context;
            var spec = DeclarationJson.Read<SecretBindingDeclaration>(operation.Declaration.Spec);
            var id = await git.ResolveAcceptedAsync(
                new ResolveAcceptedGitReferenceRequest(
                    Context: context,
                    ConsumerResourceId: operation.ResourceId,
                    Address: new ResourceAddress("Secret", spec.Secret)),
                session: session,
                ct: token);
            var consumerId = await git.ResolveAcceptedAsync(
                new ResolveAcceptedGitReferenceRequest(
                    Context: context,
                    ConsumerResourceId: operation.ResourceId,
                    Address: spec.Consumer),
                session: session,
                ct: token);

            if (id is null || consumerId is null)
                return new GitOperationResult(
                    operation.ResourceId,
                    new SecretBindingDeclarationRejected(SecretBindingDeclarationError.BindingPrerequisiteUnavailable));

            var secret = await secrets.Find(session, SecretFilters.Identity(context.TenantId, id))
                .FirstOrDefaultAsync(token);

            if (secret is null)
                return new GitOperationResult(
                    operation.ResourceId,
                    new SecretBindingDeclarationRejected(SecretBindingDeclarationError.SecretUnavailable));

            var namedSecret = await secrets.Find(
                    session,
                    SecretFilters.DeclarationBindingName(context.TenantId, operation.Declaration.Address.Name))
                .FirstOrDefaultAsync(token);

            if (namedSecret is not null && namedSecret.Id != id)
                return new GitOperationResult(
                    operation.ResourceId,
                    new SecretBindingDeclarationRejected(SecretBindingDeclarationError.ImmutableBindingChange));

            var binding = SecretBinding.Create(
                    operation.ResourceId,
                    ConsumerType(spec).Value,
                    consumerId,
                    new AllSecretDeployments(),
                    spec.KeyMappings,
                    spec.Usage) with
                {
                    Name = operation.Declaration.Address.Name,
                };
            var transition = secret.DeclareBinding(binding, clock.GetUtcNow().UtcDateTime);

            return transition switch
            {
                Secret updated => await PersistAsync(updated),
                SecretBindingSharingDenied => Rejected(SecretBindingDeclarationError.SecretUnavailable),
                SecretBindingUsageChanged => Rejected(SecretBindingDeclarationError.ImmutableBindingChange),
                SecretBindingConsumerChanged => Rejected(SecretBindingDeclarationError.ImmutableBindingChange),
                SecretBindingNameTaken => Rejected(SecretBindingDeclarationError.ImmutableBindingChange),
                SecretBindingConsumerConflict => Rejected(SecretBindingDeclarationError.ExplicitAdoptionRequired),
                UnknownSecretBindingKeys => Rejected(SecretBindingDeclarationError.SecretKeyUnavailable),
                SecretBindingCapacityExceeded => Rejected(SecretBindingDeclarationError.SecretBindingLimitReached),
                SecretBindingKeysInUse => Rejected(SecretBindingDeclarationError.SecretKeysInUse),
            };

            GitOperationResult Rejected(SecretBindingDeclarationError reason) => new(
                operation.ResourceId,
                new SecretBindingDeclarationRejected(reason));

            async Task<GitOperationResult> PersistAsync(Secret updated)
            {
                if (await admitScope(
                        new AdmitResourceScopeReferenceRequest(
                            TenantId: context.TenantId,
                            ResourceGroupId: secret.ResourceGroupId,
                            IsolationScopeId: secret.IsolationScopeId,
                            Consumer: new ResourceScopeConsumerReference(ConsumerType(spec), consumerId)),
                        session: session,
                        cancellationToken: token) is ResourceScopeReferenceUnavailable ||
                    !consumers.AllowsBeforePlacement(ConsumerType(spec)) && await admitDeployments(
                        new AdmitResourceDeploymentReferencesRequest(
                            TenantId: context.TenantId,
                            ResourceGroupId: secret.ResourceGroupId,
                            IsolationScopeId: secret.IsolationScopeId,
                            ConsumerType: ConsumerType(spec),
                            ConsumerId: consumerId,
                            AllDeployments: true,
                            DeploymentIds: []),
                        session: session,
                        cancellationToken: token) is ResourceDeploymentReferenceUnavailable)
                    return new GitOperationResult(
                        operation.ResourceId,
                        new SecretBindingDeclarationRejected(SecretBindingDeclarationError.BindingScopeUnavailable));

                if (updated == secret)
                    return new GitOperationResult(operation.ResourceId);

                await secrets.ReplaceOneAsync(
                    session,
                    SecretFilters.Identity(context.TenantId, id),
                    updated,
                    cancellationToken: token);
                await publish(session, updated, new SecretBindingAdded(binding.Id), token);
                var consumer = await loadRegistration(
                    new LoadRegisteredResourceRequest(context.TenantId, ConsumerType(spec), consumerId),
                    session,
                    token);
                var declared = updated.Bindings.Single(item => item.Id == binding.Id);
                var actor = SecretAudit.GitOps(context.SourceId, context.RunId);
                await appendAuditRecord(
                    secret.Bindings.Any(item => item.Id == binding.Id)
                        ? SecretAudit.BindingUpdatedRecord(updated, declared, actor, consumer?.Resource)
                        : SecretAudit.BindingRecord(updated, declared, SecretAudit.Bound, actor, consumer?.Resource),
                    session,
                    token);

                return new GitOperationResult(operation.ResourceId, Changed: true);
            }
        },
        ct);
}
