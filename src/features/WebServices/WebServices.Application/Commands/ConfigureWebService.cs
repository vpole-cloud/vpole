// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>The IDs of an accepted plan: of the service, its profile, and every Secret and connection of the spec.</summary>
public sealed record AcceptedWebServiceConfiguration(
    string WebServiceId,
    string ComputeProfileId,
    ImmutableDictionary<string, string> SecretIds,
    ImmutableDictionary<string, string> ConnectionIds
);

/// <summary>
///     Gives a service the whole configuration of the command and releases it, unless nothing differs. It also starts a
///     prepared service.
/// </summary>
/// <param name="ComputeProfile">Null keeps the profile that the service uses.</param>
/// <param name="ExpectedVersions">The configuration revisions that the caller may have seen. Null accepts any.</param>
[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record ConfigureWebService(
    string TenantId,
    string Name,
    WebServiceCommandSpec Spec,
    ImmutableHashSet<string> Tags,
    WebServiceExposureMode Exposure,
    int Replicas,
    string? ComputeProfile = null,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedWebServiceConfiguration? Accepted = null
) : IMediatorRequest<WebServiceCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<WebService>,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => WebServiceDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        SecretNames.Select(SecretTarget).Concat(ConnectionNames.Select(ConnectionTarget));

    internal IEnumerable<string> SecretNames =>
        Spec?.Config
            ?.SecretEnvironmentReferences
            ?.Values
            .Select(reference => reference?.Secret ?? "")
            .Distinct(StringComparer.Ordinal) ?? [];

    internal IEnumerable<string> ConnectionNames =>
        Spec?.Config
            ?.ConnectionEnvironmentReferences
            ?.Values
            .Select(reference => reference?.Connection)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal) ?? [];

    /// <summary>Reading a Secret is enough to name it. Its value still needs a binding for this service.</summary>
    internal static ResourceTarget SecretTarget(string name) => ResourceTarget.KnownByName(
        SecretResourceType.Id.Value,
        name,
        ResourceAccess.Read);

    internal static ResourceTarget ConnectionTarget(string name) => ResourceTarget.KnownByName(
        ResourceConnectionResourceType.Id.Value,
        name,
        ResourceAccess.Read);
}

public sealed class ConfigureWebServiceValidator : AbstractValidator<ConfigureWebService>
{
    public ConfigureWebServiceValidator()
    {
        RuleFor(command => command.Spec).NotNull().SetValidator(new WebServiceCommandSpecValidator());
        RuleFor(command => command.Tags).NotNull();
        RuleFor(command => command.Exposure).IsInEnum();
        RuleFor(command => command.Replicas).InclusiveBetween(1, WebServiceAutoscalingRules.MaximumReplicas);
        RuleFor(command => command)
            .Must(command => command.Spec?.Config?.PortMappings?.FirstOrDefault() is { } port &&
                WebServicePublicIngressPort.TryResolve(port.Protocol, port.TargetPort, out _))
            .When(command => command.Exposure is WebServiceExposureMode.Public)
            .WithMessage("Public web services require a TCP mapping with a numeric target port.");
    }
}

internal sealed class ConfigureWebServiceHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceByName loadService,
    ReloadWebService reloadService,
    LoadSinglePlacement loadPlacement,
    LoadResourceDeployment loadSummary,
    IGitOpsMutations git,
    WebServiceReferenceResolver references,
    WebServicePublicAccess publicAccess,
    WebServiceProvisioning provisioning,
    WebServiceCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureWebService, WebServiceCommandOutcome>
{
    /// <summary>
    ///     A build that finishes at this moment does not refuse a user, so their change reads the service again. A Git run
    ///     makes a new plan instead.
    /// </summary>
    public Task<WebServiceCommandOutcome>
        HandleAsync(ConfigureWebService command, CancellationToken cancellationToken) =>
        actors.Current is AutomationActor
            ? AttemptAsync(command, cancellationToken)
            : ResourceDeploymentRevisionRetry.RunAsync(
                ct => AttemptAsync(command, ct),
                outcome => outcome.LostRace(),
                cancellationToken);

    private async Task<WebServiceCommandOutcome> AttemptAsync(
        ConfigureWebService command,
        CancellationToken cancellationToken)
    {
        var ids = Resolve(command, actors.Current);
        var service = await loadService(command.TenantId, command.Name, cancellationToken);
        if (service is null || service.Id != ids.WebServiceId)
            return new WebServiceCommandError(new WebServiceNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(service.Id, service.ConfigurationRevision)) == false)
            return new WebServiceCommandError(new WebServiceVersionChanged(service.Id));
        if (service.Lifecycle is DeletingWebServiceLifecycle)
            return new WebServiceCommandError(new WebServiceIsDeleting(service.Id));

        // Waiting for a build configuration does not help a user when the service belongs to its repository.
        if (service.Spec.Image is UnboundSourceBuildImage)
            return ids.ByUser && await git.StatusAsync(
                new LoadGitResourceStatusRequest(service.TenantId, WebServiceDeclarations.Kind, service.Id),
                cancellationToken) is not null
                ? new WebServiceCommandError(
                    new WebServiceUpdateConflict(service.Id, WebServiceUpdateConflictReason.GitOwnedConfiguration))
                : new WebServiceCommandError(new WebServiceUpdateUnavailable(service.Id));

        var planned = SpecFor(command.Spec, service, ids);
        if (planned is WebServiceCommandError unsuitable)
            return unsuitable;
        var spec = (WebServiceSpec)planned.Value;

        if (await loadPlacement(
                new ResourceDeploymentPlanningRequest(
                    service.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    service.Id),
                cancellationToken) is not { } placement)
            return new WebServiceCommandError(new WebServiceHasNoActiveDeployments(service.Id));

        var selection = await references.SelectComputeAsync(
            new WebServiceComputeSelection(service.TenantId, command.ComputeProfile, ids.ComputeProfileId, placement),
            cancellationToken);
        if (selection is WebServiceCommandError unavailable)
            return unavailable;
        var compute = (ResourceDeploymentComputeConfiguration)selection.Value;

        DeploymentTargetPublicIngressDto? publicTarget = null;
        if (WebServicePublicAccess.Opens(command.Exposure, placement))
        {
            var admitted = await publicAccess.AdmitAsync(
                service.TenantId,
                service.IsolationScopeId,
                placement.DeploymentTargetId,
                cancellationToken);
            if (admitted is not DeploymentTargetPublicIngressDto target)
                return new WebServiceCommandError(WebServiceDeploymentWorkflow.ToAdmissionError(admitted));
            publicTarget = target;
        }

        if (Next(service) is not { } next)
        {
            var summary = await loadSummary(
                new LoadResourceDeploymentRequest(
                    service.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    service.Id),
                cancellationToken: cancellationToken);
            return await transaction.RunUnchangedAsync(
                service.TenantId,
                (session, token) => provisioning.KeepAsync(service, summary, session, token),
                cancellationToken);
        }

        return await transaction.RunAsync(
            new WebServiceUsageChange(
                service.TenantId,
                service.Id,
                new UpdateQuotaMutation<WebServiceQuotaInput>(
                    WebServiceDeploymentWorkflow.ToQuotaInput(placement.Compute, placement.FixedReplicas, service.Spec),
                    WebServiceDeploymentWorkflow.ToQuotaInput(compute, command.Replicas, next.Spec))),
            async (session, token) => await reloadService(service, session, token) is { } current
                ? await provisioning.ConfigureAsync(
                    new WebServiceConfigurationChange(
                        current,
                        next with { PlanningFence = current.PlanningFence },
                        placement,
                        compute,
                        command.Replicas,
                        publicTarget),
                    session,
                    token)
                : new WebServiceCommandError(new WebServiceChangedMeanwhile(service.Id)),
            cancellationToken);

        // Null when the command changes nothing.
        WebService? Next(WebService current)
        {
            var exposure = current.Exposure with { Mode = command.Exposure };
            var configured = spec.Image is PendingSourceBuildImage
                ? current.AcceptConfigurationAwaitingArtifact(spec, command.Tags, exposure)
                : current.ActivatePrepared(spec, command.Tags, exposure);
            if (ids.DeclaredProfile is { } profile && current.DeclaredPlacement is { } declared)
                configured = configured.BindDeclaredPlacement(
                    declared with { ComputeProfileName = profile, ComputeProfileId = compute.ComputeProfileId });

            if (configured == current && command.Replicas == placement.FixedReplicas &&
                compute.ComputeProfileId == placement.Compute.ComputeProfileId)
                return null;

            // The replicas and the profile are stored in the placement, and their release still needs its own revision.
            return configured.ActiveRevision == current.ActiveRevision
                ? configured.ChangePlacementConfiguration()
                : configured;
        }
    }

    /// <summary>
    ///     A user's IDs come only from the authorization of this command, Git's only from its accepted plan. Neither
    ///     looks a name up again.
    /// </summary>
    private ResolvedIds Resolve(ConfigureWebService command, Actor actor)
    {
        if (authorizedNames.IdOf(command, actor) is { } webServiceId)
            return new ResolvedIds(
                ByUser: true,
                webServiceId,
                null,
                command.SecretNames.ToImmutableDictionary(
                    name => name,
                    name => authorizedNames.TargetIdOf(command, ConfigureWebService.SecretTarget(name), actor)!,
                    StringComparer.Ordinal),
                command.ConnectionNames.ToImmutableDictionary(
                    name => name,
                    name => authorizedNames.TargetIdOf(command, ConfigureWebService.ConnectionTarget(name), actor)!,
                    StringComparer.Ordinal),
                null);

        var accepted = command.Accepted ?? throw new InvalidOperationException(
            "An automation actor configures only a service that it accepted.");
        return new ResolvedIds(
            ByUser: false,
            accepted.WebServiceId,
            accepted.ComputeProfileId,
            accepted.SecretIds,
            accepted.ConnectionIds,
            command.ComputeProfile);
    }

    private static WebServiceSpecOutcome SpecFor(
        WebServiceCommandSpec spec,
        WebService service,
        ResolvedIds ids)
    {
        if (ImageFor(spec.Image, service) is not WebServiceImage image)
            return new WebServiceCommandError(
                new WebServiceImageMismatched(
                    service.Id,
                    spec.Image is null
                        ? WebServiceImageMismatch.ImageRequired
                        : WebServiceImageMismatch.ImageComesFromBuild));

        var used = service.Spec.Config.ConnectionEnvironmentReferences;
        if (spec.Config.ConnectionEnvironmentReferences is null && ConflictOfKept(spec.Config, used) is { } conflict)
            return new WebServiceCommandError(conflict);
        var connections = ImmutableDictionary.CreateBuilder<string, ConnectionEnvironmentReference>();
        foreach (var (variable, value) in spec.Config.ConnectionEnvironmentReferences ?? [])
        {
            var kept = used.GetValueOrDefault(variable);
            if (value.Connection is null && (kept is null || kept.ValueKind != value.ValueKind ||
                    kept.ConfigurationKey != value.ConfigurationKey))
                return new WebServiceCommandError(new WebServiceConnectionNameRequired(variable));
            connections.Add(
                variable,
                value.Connection is { } name
                    ? new ConnectionEnvironmentReference(
                        ids.ConnectionIds[name],
                        value.ValueKind,
                        value.ConfigurationKey)
                    : kept!);
        }

        return spec.ToDomain(
            image,
            spec.Config.SecretEnvironmentReferences.ToImmutableDictionary(
                pair => pair.Key,
                pair => new SecretEnvironmentReference(ids.SecretIds[pair.Value.Secret], pair.Value.Key)),
            spec.Config.ConnectionEnvironmentReferences is null ? used : connections.ToImmutable());
    }

    /// <summary>The validator sees only the names of the command, so the kept ones are compared with them here.</summary>
    private static WebServiceKeptConnectionConflict? ConflictOfKept(
        WebServiceConfiguration requested,
        ImmutableDictionary<string, ConnectionEnvironmentReference> kept)
    {
        var name = requested.EnvironmentVariables
            .Keys
            .Concat(requested.SecretEnvironmentReferences.Keys)
            .Where(kept.ContainsKey)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        return name is not null || kept.Count + requested.SecretEnvironmentReferences.Count >
            WebServiceCommandSpecValidator.MaximumReferences
                ? new WebServiceKeptConnectionConflict(name)
                : null;
    }

    /// <summary>Null when the service cannot take the image, or the lack of one.</summary>
    private static WebServiceImage? ImageFor(WebServiceImageReference? requested, WebService service) =>
        service.Spec.Image switch
        {
            // The registry access of an image stays only while the repository is the same.
            ImageInfo current when requested is not null => new ImageInfo(
                requested.Server,
                requested.Name,
                requested.Tag,
                requested.Server == current.Server && requested.Name == current.Name ? current.SecretName : null),
            PendingSourceBuildImage or DeliveredSourceBuildImage when requested is null => service.Spec.Image,
            ImageInfo or PendingSourceBuildImage or DeliveredSourceBuildImage or UnboundSourceBuildImage => null,
        };

    private union WebServiceSpecOutcome(WebServiceSpec, WebServiceCommandError);

    /// <param name="DeclaredProfile">The profile as the manifest names it. Null for a user.</param>
    private sealed record ResolvedIds(
        bool ByUser,
        string WebServiceId,
        string? ComputeProfileId,
        ImmutableDictionary<string, string> SecretIds,
        ImmutableDictionary<string, string> ConnectionIds,
        string? DeclaredProfile
    );
}
