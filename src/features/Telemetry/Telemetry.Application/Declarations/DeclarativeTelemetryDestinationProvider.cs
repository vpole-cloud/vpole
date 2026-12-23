// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>
///     <c>TelemetryDestination</c>. Prepare registers the destination, so that a <c>SecretBinding</c> can name it;
///     Configure verifies that access and applies changed settings.
/// </summary>
internal sealed class DeclarativeTelemetryDestinationProvider(
    IMongoCollection<TelemetryDestination> destinations,
    TelemetryDestinationWrites writes,
    TelemetryDeclarationReferences references,
    LoadIsolationScopePlanningSnapshot loadScope,
    FenceIsolationScopePlanningSnapshot fenceScope,
    LoadConsumerSecretPlanningSnapshot loadSecrets,
    FenceConsumerSecretPlanningSnapshot fenceSecrets,
    IGitOperationCommands commands,
    TimeProvider clock
) : TelemetryDeclarationProvider<TelemetryDestination>(commands), IDeclarativeRegisteredResourceProvider
{
    public override string Kind => TelemetryDeclarationKinds.Destination;

    public int MaximumNameLength => TelemetryDestinationFactory.MaximumNameLength;

    public ResourceTypeId ResourceType => TelemetryResourceTypes.Destination;

    public override JsonElement NormalizeAndValidate(JsonElement spec) =>
        TelemetryDestinationDeclaration.NormalizeAndValidate(spec);

    public override DeclarationFacts Facts(JsonElement spec)
    {
        var declaration = TelemetryDestinationDeclaration.Read(spec);
        return new DeclarationFacts(
            new ResourceAddress("ResourceGroup", declaration.ResourceGroup),
            [],
            declaration.References().ToArray(),
            [],
            []);
    }

    public override IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec)
    {
        var facts = Facts(spec);
        return
        [
            new DeclarationStep(
                DeclarationPhase.Prepare,
                facts.References
                    .Select(reference => reference.Target)
                    .Append(facts.Scope!)
                    .Distinct()
                    .Select(target => new DeclarationDependency(target, DeclarationPhase.Prepare))
                    .ToArray()),
            new DeclarationStep(
                DeclarationPhase.Configure,
                [new DeclarationDependency(address, DeclarationPhase.Prepare)]),
        ];
    }

    protected override async Task<TelemetryDestination?> FindByIdAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) => await destinations.Find(session, TelemetryDestinationFilters.ById(tenantId, id))
        .FirstOrDefaultAsync(ct);

    protected override async Task<TelemetryDestination?> FindByNameAsync(
        string tenantId,
        string name,
        IClientSessionHandle session,
        CancellationToken ct) => await destinations.Find(session, TelemetryDestinationFilters.ByName(tenantId, name))
        .FirstOrDefaultAsync(ct);

    protected override StoredTelemetryDeclaration Describe(TelemetryDestination destination) => new(
        destination.Id,
        destination.Name,
        destination.Revision,
        Project(new Placement(destination.ResourceGroupId, destination.IsolationScopeId), destination.Settings));

    protected override async Task<ProjectDesiredDeclarationOutcome> ProjectAsync(
        TelemetryDeclarationRead read,
        CancellationToken ct)
    {
        var declaration = TelemetryDestinationDeclaration.Read(read.Declaration.Spec);
        var secretIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var secret in declaration.References()
                     .Select(reference => reference.Target)
                     .Where(target => target.Kind == "Secret")
                     .Distinct())
        {
            if (await references.ResolveAsync(read, secret, ct) is not { } secretId)
                return Blocked(new DeclarationReferenceUnavailable(secret));
            secretIds.Add(secret.Name, secretId);
        }

        var loaded = await LoadScopeAsync(read, declaration, ct);
        if (loaded is DeclarationReadBlocked blocked)
            return blocked;
        var scope = (IsolationScopePlanningSnapshot)loaded.Value;

        var settings = declaration.ToSettings(secretIds);
        List<DeclarationDocumentVersion> dependencies =
        [
            new(ResourceGroupVersionKeys.Revision(scope.ResourceGroupId), scope.ResourceGroupRevision),
            new(ResourceGroupVersionKeys.IsolationScopeRevision(scope.IsolationScopeId), scope.ScopeRevision),
        ];
        switch (read.Operation?.Phase)
        {
            // New settings may need a grant that the next phase gives, so an existing destination keeps the old ones.
            case DeclarationPhase.Prepare:
                if (await FindByIdAsync(read.TenantId, read.Operation.ResourceId, read.Session, ct) is { } existing)
                    settings = existing.Settings;
                break;
            case DeclarationPhase.Configure when settings.SecretKeys.Length > 0:
                var secrets = await loadSecrets(SecretRequest(read, scope, settings), read.Session, ct);
                if (secrets is ConsumerSecretReferenceUnavailable unavailable)
                    return Blocked(
                        unavailable.Reason == ConsumerSecretReferenceError.SecretValuesMissing
                            ? new TelemetryDeclarationSecretValuesMissing()
                            : new TelemetryDeclarationSecretAccessUnavailable());
                foreach (var secret in ((ConsumerSecretPlanningSnapshot)secrets.Value).Secrets)
                {
                    dependencies.Add(new(SecretVersionKeys.Revision(secret.SecretId), secret.Revision));
                    dependencies.Add(new(SecretVersionKeys.ReferenceFence(secret.SecretId), secret.ReferenceFence));
                }

                break;
        }

        return Project(new Placement(scope.ResourceGroupId, scope.IsolationScopeId), settings) with
        {
            Dependencies = new DeclarationVersionToken(dependencies),
        };
    }

    protected override async Task<bool> FenceAsync(
        TelemetryDeclarationRead read,
        DeclarationProjection desired,
        TelemetryDestination? current,
        CancellationToken ct)
    {
        var declaration = TelemetryDestinationDeclaration.Read(read.Declaration.Spec);
        if ((await LoadScopeAsync(read, declaration, ct)).Value is not IsolationScopePlanningSnapshot scope ||
            await fenceScope(scope, read.Session, ct) is not IsolationScopePlanningFenced)
            return false;

        var settings = Settings(desired);
        if (read.Operation is { Phase: DeclarationPhase.Configure } && settings.SecretKeys.Length > 0 &&
            (await loadSecrets(SecretRequest(read, scope, settings), read.Session, ct) is not
                    ConsumerSecretPlanningSnapshot secrets ||
                await fenceSecrets(secrets, read.Session, ct) is not ConsumerSecretPlanningFenced))
            return false;

        return current is null || (await destinations.UpdateOneAsync(
            read.Session,
            TelemetryDestinationFilters.AtRevision(current.TenantId, current.Id, current.Revision),
            Builders<TelemetryDestination>.Update.Inc(destination => destination.ReferenceFence, 1),
            cancellationToken: ct)).ModifiedCount == 1;
    }

    protected override async Task<GitOperationResult> ApplyAsync(PlannedTelemetryChange change, CancellationToken ct)
    {
        var settings = Settings(change.Desired);
        if (change.ExpectedRevision != 0)
            return await writes.ChangeAsync(
                    new ChangeTelemetryDestinationCommand(
                        change.TenantId,
                        change.Operation.ResourceId,
                        change.ExpectedRevision,
                        settings,
                        TelemetrySecretGrants.DeclaredSeparately),
                    ct) switch
                {
                    TelemetryDestination => change.Changed(),
                    TelemetryDestinationMissing or TelemetryDestinationRevisionConflict or TelemetryDestinationGitOwned
                        => change.Failed(new DeclarationPreconditionsChanged()),
                    TelemetryDestinationSecretAccessDenied => change.Failed(
                        new TelemetryDeclarationSecretAccessUnavailable()),
                    ActorDeclined declined => Declined(declined),
                };

        var placement = DeclarationJson.Read<Placement>(change.Desired.Identity);
        var destination = TelemetryDestinationFactory.Create(
            new TelemetryDestinationFactory.Placement(
                change.TenantId,
                placement.ResourceGroupId,
                placement.IsolationScopeId),
            change.Name,
            settings,
            new TelemetryDestinationFactory.CreateOptions(
                change.Operation.ResourceId,
                clock.GetUtcNow().UtcDateTime));
        return await writes.CreateAsync(destination, TelemetrySecretGrants.DeclaredSeparately, ct) switch
        {
            TelemetryDestination => change.Changed(),
            TelemetryDestinationNameAlreadyExists => change.Failed(new TelemetryDeclarationDestinationNameExists()),
            TelemetryDestinationScopeUnavailable => change.Failed(new TelemetryDeclarationScopeUnavailable()),
            TelemetryDestinationRegistrationConflict => change.Failed(new TelemetryDeclarationRegistrationConflict()),
            TelemetryDestinationSecretAccessDenied => change.Failed(new TelemetryDeclarationSecretAccessUnavailable()),
            ActorDeclined declined => Declined(declined),
        };
    }

    protected override async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        TelemetryDestination current,
        CancellationToken ct) => await writes.DeleteAsync(
            new DeleteTelemetryDestinationCommand(current.TenantId, current.Id, current.Revision),
            ct) switch
        {
            TelemetryDestinationDeleted => new GitLifecycleResourceRemoved(),
            TelemetryDestinationMissing or TelemetryDestinationRevisionConflict or TelemetryDestinationGitOwned =>
                new DeclarationPreconditionsChanged(),
            TelemetryDestinationInUse => Blocked(new TelemetryDeclarationDestinationInUse()),
            TelemetryDestinationRegistrationConflict => Blocked(new TelemetryDeclarationRegistrationConflict()),
            ActorDeclined declined => RemovalDeclined(declined),
        };

    private async Task<LoadTelemetryScopeOutcome> LoadScopeAsync(
        TelemetryDeclarationRead read,
        TelemetryDestinationDeclaration declaration,
        CancellationToken ct)
    {
        var group = new ResourceAddress("ResourceGroup", declaration.ResourceGroup);
        if (await references.ResolveAsync(read, group, ct) is not { } groupId)
            return Blocked(new DeclarationReferenceUnavailable(group));

        string? scopeId = null;
        if (declaration.IsolationScope is { } name)
        {
            var address = new ResourceAddress("IsolationScope", name);
            scopeId = await references.ResolveAsync(read, address, ct);
            if (scopeId is null)
                return Blocked(new DeclarationReferenceUnavailable(address));
        }

        // Without a name, the group's default scope is loaded.
        return await loadScope(new IsolationScopePlanningRequest(read.TenantId, groupId, scopeId), read.Session, ct) is
            IsolationScopePlanningSnapshot scope
            ? scope
            : Blocked(new TelemetryDeclarationScopeUnavailable());
    }

    private static ConsumerSecretPlanningRequest SecretRequest(
        TelemetryDeclarationRead read,
        IsolationScopePlanningSnapshot scope,
        TelemetryDestinationSettings settings) => new(
        read.TenantId,
        scope.ResourceGroupId,
        scope.IsolationScopeId,
        TelemetryResourceTypes.Destination,
        read.Operation!.ResourceId,
        [],
        settings.SecretKeys.Select(key => new ConsumerSecretKeyReference(key.SecretId, key.Key)).ToArray(),
        []);

    private static DeclarationProjection Project(Placement placement, TelemetryDestinationSettings settings) => new(
        DeclarationJson.Write(placement),
        DeclarationJson.Write(settings.ToDto()));

    private static TelemetryDestinationSettings Settings(DeclarationProjection projection) =>
        DeclarationJson.Read<TelemetryDestinationSettingsDto>(projection.Configuration).ToDomain();

    /// <summary>What a destination can never change.</summary>
    private sealed record Placement(
        string ResourceGroupId,
        string IsolationScopeId
    );
}

internal union LoadTelemetryScopeOutcome(IsolationScopePlanningSnapshot, DeclarationReadBlocked);
