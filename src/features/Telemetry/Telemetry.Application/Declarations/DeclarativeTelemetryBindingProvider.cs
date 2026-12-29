// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>
///     <c>TelemetryBinding</c>: the choice of one service. The service is its identity, so a manifest that names another
///     service replaces the binding. The destination may be in another resource group.
/// </summary>
internal sealed class DeclarativeTelemetryBindingProvider(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryDestination> destinations,
    BindableTelemetryResources bindable,
    TelemetryBindingWrites writes,
    TelemetryDeclarationReferences references,
    TelemetryDestinationReferences destinationReferences,
    LoadResourceRegistrationPlanningSnapshot loadService,
    FenceRegisteredResource fenceService,
    IGitOperationCommands commands
) : TelemetryDeclarationProvider<TelemetryBinding>(commands)
{
    /// <summary>One service has at most one binding in a repository.</summary>
    private const string ServiceRelation = "pole.telemetry/service-binding";

    public override string Kind => TelemetryDeclarationKinds.Binding;

    public override JsonElement NormalizeAndValidate(JsonElement spec) =>
        TelemetryBindingDeclaration.NormalizeAndValidate(spec, bindable);

    public override DeclarationFacts Facts(JsonElement spec)
    {
        var declaration = TelemetryBindingDeclaration.Read(spec);
        var service = new DeclaredReference(declaration.Service, TelemetryBindingDeclaration.ServiceField);
        return new DeclarationFacts(
            null,
            [],
            declaration.DestinationAddress is { } destination
                ? [service, new DeclaredReference(destination, TelemetryBindingDeclaration.DestinationField)]
                : [service],
            [new DeclarationExclusiveRelation(ServiceRelation, declaration.Service, declaration.Service)],
            [],
            ReferencesShareScope: false);
    }

    public override IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec)
    {
        var declaration = TelemetryBindingDeclaration.Read(spec);
        var service = new DeclarationDependency(declaration.Service, DeclarationPhase.Prepare);
        // The service's Configure does not wait: a rollout must not depend on a telemetry destination.
        return
        [
            new DeclarationStep(
                DeclarationPhase.Bind,
                declaration.DestinationAddress is { } destination
                    ? [service, new DeclarationDependency(destination, DeclarationPhase.Configure)]
                    : [service]),
        ];
    }

    protected override async Task<TelemetryBinding?> FindByIdAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) => await bindings.Find(session, TelemetryBindingFilters.ById(tenantId, id))
        .FirstOrDefaultAsync(ct);

    protected override async Task<TelemetryBinding?> FindByNameAsync(
        string tenantId,
        string name,
        IClientSessionHandle session,
        CancellationToken ct) => await bindings.Find(session, TelemetryBindingFilters.ByDeclarationName(tenantId, name))
        .FirstOrDefaultAsync(ct);

    protected override StoredTelemetryDeclaration Describe(TelemetryBinding binding) => new(
        binding.Id,
        binding.DeclarationName,
        binding.Revision,
        Project(new BoundService(binding.ResourceType, binding.ResourceId), binding.Delivery.ToInput()));

    protected override async Task<ProjectDesiredDeclarationOutcome> ProjectAsync(
        TelemetryDeclarationRead read,
        CancellationToken ct)
    {
        var declaration = TelemetryBindingDeclaration.Read(read.Declaration.Spec);
        var type = bindable.FindByKind(declaration.Service.Kind)!.Value;
        if (await references.ResolveAsync(read, declaration.Service, ct) is not { } serviceId)
            return Blocked(new DeclarationReferenceUnavailable(declaration.Service));

        TelemetryDeliveryInput delivery = new OptedOutDeliveryInput();
        if (declaration.DestinationAddress is { } address)
        {
            if (await references.ResolveAsync(read, address, ct) is not { } destinationId)
                return Blocked(new DeclarationReferenceUnavailable(address));
            delivery = new DestinationDeliveryInput(destinationId, declaration.Signals!);
        }

        // A preview may name resources that the same run creates, so only an operation checks that they exist.
        if (read.Operation is { } operation)
        {
            if (await loadService(
                    new LoadRegisteredResourceRequest(read.TenantId, type, serviceId),
                    read.Session,
                    ct) is null)
                return Blocked(new TelemetryDeclarationServiceUnavailable());
            if (delivery is DestinationDeliveryInput { DestinationId: var id } && !await destinations
                    .Find(read.Session, TelemetryDestinationFilters.ById(read.TenantId, id))
                    .AnyAsync(ct))
                return Blocked(new TelemetryDeclarationDestinationUnavailable());
            if (await bindings.Find(
                        read.Session,
                        TelemetryBindingFilters.ForResource(read.TenantId, type.Value, serviceId))
                    .FirstOrDefaultAsync(ct) is { } existing && existing.Id != operation.ResourceId)
                return Blocked(new TelemetryDeclarationBindingExists());
        }

        return Project(new BoundService(type.Value, serviceId), delivery);
    }

    /// <summary>Every write of a binding fences its service, so that fence also protects the binding itself.</summary>
    protected override async Task<bool> FenceAsync(
        TelemetryDeclarationRead read,
        DeclarationProjection desired,
        TelemetryBinding? current,
        CancellationToken ct)
    {
        var service = Service(desired);
        return await fenceService(
            new FenceRegisteredResourceRequest(
                read.TenantId,
                ResourceTypeId.Create(service.ResourceType),
                service.ResourceId),
            read.Session,
            ct) is not null && (Delivery(desired) is not DestinationDelivery delivery ||
            await destinationReferences.FenceAsync(
                read.TenantId,
                delivery.DestinationId,
                read.Session,
                ct) is not null);
    }

    protected override async Task<GitOperationResult> ApplyAsync(PlannedTelemetryChange change, CancellationToken ct)
    {
        var service = Service(change.Desired);
        return await writes.SetAsync(
                new SetTelemetryBindingCommand(
                    change.TenantId,
                    service.ResourceType,
                    service.ResourceId,
                    [
                        change.ExpectedRevision == 0
                            ? TelemetryChoiceVersions.NothingChosen(service.ResourceId)
                            : new ResourceVersion(change.Operation.ResourceId, change.ExpectedRevision),
                    ],
                    Delivery(change.Desired),
                    new TelemetryBindingDeclarationIdentity(change.Operation.ResourceId, change.Name)),
                ct) switch
            {
                TelemetryBinding => change.Changed(),
                TelemetryBindingRevisionChanged or TelemetryBindingGitOwned => change.Failed(
                    new DeclarationPreconditionsChanged()),
                TelemetryResourceUnsupported or TelemetryResourceUnavailable => change.Failed(
                    new TelemetryDeclarationServiceUnavailable()),
                TelemetryDestinationMissing => change.Failed(new TelemetryDeclarationDestinationUnavailable()),
                ActorDeclined declined => Declined(declined),
            };
    }

    protected override async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        TelemetryBinding current,
        CancellationToken ct) => await writes.RemoveAsync(
            new RemoveTelemetryBindingCommand(
                current.TenantId,
                current.ResourceType,
                current.ResourceId,
                [TelemetryChoiceVersions.Of(current, current.ResourceId)]),
            ct) switch
        {
            TelemetryBindingRemoved => new GitLifecycleResourceRemoved(),
            // Missing means that the service was just deleted; its cleanup removes the binding.
            TelemetryBindingMissing or TelemetryBindingRevisionChanged or TelemetryBindingGitOwned =>
                new DeclarationPreconditionsChanged(),
            ActorDeclined declined => RemovalDeclined(declined),
        };

    private static DeclarationProjection Project(BoundService service, TelemetryDeliveryInput delivery) => new(
        DeclarationJson.Write(service),
        DeclarationJson.Write(delivery));

    private static BoundService Service(DeclarationProjection projection) =>
        DeclarationJson.Read<BoundService>(projection.Identity);

    private static TelemetryDelivery Delivery(DeclarationProjection projection) =>
        DeclarationJson.Read<TelemetryDeliveryInput>(projection.Configuration).ToDomain();

    /// <summary>What a binding can never change.</summary>
    private sealed record BoundService(
        string ResourceType,
        string ResourceId
    );
}
