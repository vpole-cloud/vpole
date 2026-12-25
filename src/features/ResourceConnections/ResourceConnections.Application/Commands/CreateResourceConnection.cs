// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Domain;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Commands;

/// <summary>The IDs that the approved Git plan gave to the names in a declaration.</summary>
public sealed record AcceptedResourceConnection(
    string ConnectionId,
    AuthorizedResource Source,
    AuthorizedResource Destination
);

/// <summary>
///     Lets the source reach one endpoint of the destination. The connection joins the groups of both resources, so a user
///     needs the permission in each of them.
/// </summary>
[RequiresTenantPermission(ResourceConnectionsPermissions.Write)]
public sealed record CreateResourceConnection(
    string TenantId,
    string Name,
    ResourceReference Source,
    ResourceReference Destination,
    string Endpoint,
    AcceptedResourceConnection? Accepted = null
) : IMediatorRequest<ResourceConnectionCommandOutcome>, ITenantResourceCommand, ITenantResourceByKindOperation,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => DeclarativeResourceConnectionProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    ResourceReference ITenantResourceByKindOperation.PrimaryResource => Source;
    string ITenantResourceByKindOperation.PrimaryResourceKindField => "source.kind";
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [DestinationTarget];

    internal ResourceTarget DestinationTarget =>
        ResourceTarget.ByKind(Destination, ResourceConnectionsPermissions.Write, "destination.kind");
}

public sealed class CreateResourceConnectionValidator : AbstractValidator<CreateResourceConnection>
{
    public CreateResourceConnectionValidator()
    {
        RuleFor(command => command.Name)
            .Must(ResourceConnectionName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (at most {ResourceConnectionName.MaximumLength} characters).");
        RuleFor(command => command.Source).NotNull();
        When(
            command => command.Source is not null,
            () => RuleFor(command => command.Source.Name).Must(IsText).WithMessage("The source needs a name."));
        RuleFor(command => command.Destination).NotNull();
        When(
            command => command.Destination is not null,
            () => RuleFor(command => command.Destination.Name)
                .Must(IsText)
                .WithMessage("The destination needs a name."));
        RuleFor(command => command.Endpoint)
            .Must(endpoint => IsText(endpoint) && endpoint.Length <= 100)
            .WithMessage("Endpoint must be the ID of an endpoint of the destination.");
    }

    // Resources made before a name rule keep their names, so this only refuses what no name can contain.
    private static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

internal sealed class CreateResourceConnectionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    ResourceConnectionEndpointCatalog endpoints,
    MongoCreateResourceConnection creation,
    ResourceConnectionAuditEntries auditEntries,
    IActorCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateResourceConnection, ResourceConnectionCommandOutcome>
{
    public async Task<ResourceConnectionCommandOutcome> HandleAsync(
        CreateResourceConnection command,
        CancellationToken cancellationToken)
    {
        var resolved = Resolve(command, actors.Current);
        var sourceType = ResourceTypeId.Create(resolved.Source.ResourceTypeName);
        var destinationType = ResourceTypeId.Create(resolved.Destination.ResourceTypeName);
        if (!endpoints.SupportsDestination(destinationType))
            return new ResourceConnectionCommandError(new ConnectionEndpointUnsupported());
        if (!endpoints.SupportsSource(sourceType))
            return new ResourceConnectionCommandError(new ConnectionSourceUnsupported());

        var definition = new CreateResourceConnectionCommand(
            command.TenantId,
            command.Name,
            sourceType,
            resolved.Source.ResourceId,
            destinationType,
            resolved.Destination.ResourceId,
            command.Endpoint);
        return await transaction.RunAsync<ResourceConnectionCommandOutcome>(
            async (session, token) => await creation.CreateAsync(
                    resolved.ConnectionId,
                    definition,
                    session,
                    token) switch
                {
                    ResourceConnection connection => await SavedAsync(connection, session, token),
                    ConnectionResourceMissing error => Refused(error),
                    ConnectionEndpointUnsupported error => Refused(error),
                    ConnectionSourceHasNoPlacements error => Refused(error),
                    ConnectionPlacementDeleting error => Refused(error),
                    ConnectionDestinationTargetMissing error => Refused(error),
                    ConnectionDestinationTargetAmbiguous error => Refused(error),
                    ConnectionNameAlreadyExists error => Refused(error),
                },
            declined => new ResourceConnectionCommandError(declined),
            cancellationToken);
    }

    /// <summary>
    ///     The IDs that were authorized for the names: for a user by role, for Git by its accepted plan. No name is looked
    ///     up again, because it can belong to another resource by now.
    /// </summary>
    private AcceptedResourceConnection Resolve(CreateResourceConnection command, Actor actor) =>
        authorizedNames.ResourceOf(command, actor) is { } source &&
        authorizedNames.TargetOf(command, command.DestinationTarget, actor) is { } destination
            ? new AcceptedResourceConnection(ObjectId.GenerateNewId().ToString(), source, destination)
            : command.Accepted ?? throw new InvalidOperationException(
                "An automation actor connects only resources that it accepted.");

    private async Task<ActorCommandStep<ResourceConnectionCommandOutcome>> SavedAsync(
        ResourceConnection connection,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => new ActorCommandWritten<ResourceConnectionCommandOutcome>(
        new ResourceConnectionSaved(connection.Id, connection.Generation),
        await auditEntries.MutationAsync(
            connection,
            ResourceConnectionAudit.Created,
            session,
            cancellationToken));

    private static ActorCommandStep<ResourceConnectionCommandOutcome> Refused(ResourceConnectionCommandError error) =>
        new ActorCommandRefused<ResourceConnectionCommandOutcome>(error);
}
