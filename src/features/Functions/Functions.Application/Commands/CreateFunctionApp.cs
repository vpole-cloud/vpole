// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Commands;

/// <summary>Without a scope the app gets the default scope of its group, without a profile the default profile.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionAppPlacementSpec(
    string? IsolationScope = null,
    string? ComputeProfile = null
);

/// <summary>
///     Creates an app that is ready to run. It takes the steps of <see cref="PrepareFunctionApp" /> and
///     <see cref="ConfigureFunctionApp" /> in one transaction, so both ways of creating an app end in the same state.
/// </summary>
[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record CreateFunctionApp(
    string TenantId,
    string Name,
    string FunctionRoute,
    string ResourceGroup,
    FunctionAppSpec Spec,
    ImmutableHashSet<string> Tags,
    FunctionAppPlacementSpec? Placement = null
) : IMediatorRequest<FunctionCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => FunctionDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => NamedFunctionSecrets.TargetsOf(Spec);
}

public sealed class CreateFunctionAppValidator : AbstractValidator<CreateFunctionApp>
{
    public CreateFunctionAppValidator()
    {
        RuleFor(command => command.Name)
            .Must(FunctionAppName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {FunctionAppName.MaximumLength} characters).");
        RuleFor(command => command.FunctionRoute)
            .Cascade(CascadeMode.Stop)
            .Must(route => !FunctionRoute.IsReserved(route))
            .WithMessage("Function route is reserved.")
            .Must(FunctionRoute.IsValid)
            .WithMessage(
                "Function route must start with a lowercase letter, end with a letter or digit, and contain only " +
                $"lowercase letters, digits and hyphens ({FunctionRoute.MinimumLength} to " +
                $"{FunctionRoute.MaximumLength} characters).");
        RuleFor(command => command.ResourceGroup).NotEmpty();
        RuleFor(command => command.Spec).NotNull().SetValidator(new FunctionAppSpecValidator());
        RuleFor(command => command.Tags).NotNull();
    }
}

internal sealed class CreateFunctionAppHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    FunctionReferenceResolver references,
    FunctionProvisioning provisioning,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateFunctionApp, FunctionCommandOutcome>
{
    public async Task<FunctionCommandOutcome> HandleAsync(
        CreateFunctionApp command,
        CancellationToken cancellationToken)
    {
        var actor = actors.Current;
        var groupId = authorizedNames.IdOf(command, actor) ?? throw new InvalidOperationException(
            $"An automation actor creates an app through {nameof(PrepareFunctionApp)}, with the IDs it accepted.");
        var resolved = await references.ResolveAsync(
            command.TenantId,
            groupId,
            command.Placement ?? new FunctionAppPlacementSpec(),
            cancellationToken);
        if (resolved is FunctionCommandError unavailable)
            return unavailable;
        var selected = (SelectedFunctionReferences)resolved.Value;

        var functionAppId = ObjectId.GenerateNewId().ToString();
        var spec = command.Spec.ToRevisionSpec(
            NamedFunctionSecrets.IdsOf(command.Spec, command, authorizedNames, actor),
            handlersOf: null,
            currentImage: null);
        var quota = FunctionQuotaAllocation.Peak(
            FunctionQuotaAllocation.Prepared,
            FunctionQuotaAllocation.FromRevision(spec));
        return await transaction.RunAsync(
            new FunctionUsageChange(
                command.TenantId,
                functionAppId,
                new CreateQuotaMutation<FunctionQuotaAllocation>(quota)),
            async (session, token) =>
            {
                var preparation = new FunctionPreparation(
                    command.TenantId,
                    functionAppId,
                    command.Name,
                    command.FunctionRoute,
                    spec.Resources,
                    selected);
                var prepared = await provisioning.PrepareAsync(preparation, session, token);
                if (prepared is not PlacedFunctionApp { Placement: { } placement } created)
                    return prepared;

                var configured = await provisioning.ConfigureAsync(
                    new FunctionConfigurationChange(
                        created.App,
                        spec,
                        command.Tags,
                        quota,
                        PreviousSecrets: [],
                        new FunctionPlacementVersion(
                            placement.DeploymentId,
                            placement.DeploymentRevision,
                            placement.IsolationScopeId,
                            selected.Compute.ComputeProfileId),
                        selected.Compute.ToFunctionResourceDeploymentConfiguration(spec.Resources)),
                    session,
                    token);
                return configured is PlacedFunctionApp placed
                    ? placed with
                    {
                        AuditEntry = FunctionAudit.Entry(
                            placed.App,
                            FunctionAudit.Created,
                            FunctionAudit.CreationChanges(spec, selected.Compute.DisplayName)),
                    }
                    : configured;
            },
            cancellationToken);
    }
}
