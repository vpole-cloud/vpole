// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.Functions.Application.Commands;

internal sealed record SelectedFunctionReferences(
    string ResourceGroupId,
    string? IsolationScopeId,
    DeploymentTargetLookupDto Target,
    ResolvedComputeProfile Compute
);

internal union ResolveFunctionReferencesOutcome(SelectedFunctionReferences, FunctionCommandError);

internal sealed record FunctionComputeSelection(
    string TenantId,
    string? Name,
    string? AcceptedId,
    FunctionResources Resources,
    ResourceDeploymentPlanningItem Current
);

internal union SelectFunctionComputeOutcome(ResourceDeploymentComputeConfiguration, FunctionCommandError);

internal sealed class FunctionReferenceResolver(
    ResolveNamedIsolationScope resolveScope,
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChangeComputeProfile changeCompute
)
{
    public async Task<ResolveFunctionReferencesOutcome> ResolveAsync(
        string tenantId,
        string resourceGroupId,
        FunctionAppPlacementSpec placement,
        CancellationToken cancellationToken)
    {
        string? scopeId = null;
        if (placement.IsolationScope is { } scopeName)
        {
            if (!ResourceTechnicalName.IsValid(scopeName) || await resolveScope(
                    new NamedIsolationScopeRequest(tenantId, resourceGroupId, scopeName),
                    cancellationToken) is not IsolationScopePlanningSnapshot scope)
                return Unavailable(FunctionReference.IsolationScope, scopeName);
            scopeId = scope.IsolationScopeId;
        }

        return await SelectAsync(
            new FunctionReferenceIds(
                tenantId,
                resourceGroupId,
                scopeId,
                null,
                ChooseCompute(null, placement.ComputeProfile)),
            cancellationToken);
    }

    public Task<ResolveFunctionReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedFunctionReferences accepted,
        CancellationToken cancellationToken) => SelectAsync(
        new FunctionReferenceIds(
            tenantId,
            accepted.ResourceGroupId,
            accepted.IsolationScopeId,
            accepted.DeploymentTargetId,
            new AcceptedComputeProfile(accepted.ComputeProfileId)),
        cancellationToken);

    /// <summary>
    ///     Finishes the target before it looks at the profile. Otherwise a refused target would tell whether the named
    ///     profile exists.
    /// </summary>
    private async Task<ResolveFunctionReferencesOutcome> SelectAsync(
        FunctionReferenceIds ids,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                ids.TenantId,
                FunctionResourceDeployment.ResourceType,
                ids.IsolationScopeId,
                ids.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None,
                FunctionResourceDeployment.GatewaySourceName),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new FunctionCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        return await chooseCompute(
                new ChooseComputeProfileRequest(
                    ids.Compute,
                    target.Id,
                    ids.TenantId,
                    FunctionResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile compute => new SelectedFunctionReferences(
                    ids.ResourceGroupId,
                    ids.IsolationScopeId,
                    target,
                    compute),
                NamedComputeProfileUnavailable unavailable => Unavailable(
                    FunctionReference.ComputeProfile,
                    unavailable.TechnicalName),
                ComputeProfileResolutionError error => new FunctionCommandError(error),
            };
    }

    /// <summary>
    ///     A placement keeps the values of the profile it already uses, even when that profile is closed now. The CPU and
    ///     memory always come from the app itself.
    /// </summary>
    public async Task<SelectFunctionComputeOutcome> SelectComputeAsync(
        FunctionComputeSelection selection,
        CancellationToken cancellationToken)
    {
        var current = selection.Current;
        return await changeCompute(
                current.Compute.ComputeProfileId,
                new ChooseComputeProfileRequest(
                    ChooseCompute(selection.AcceptedId, selection.Name),
                    current.DeploymentTargetId,
                    selection.TenantId,
                    FunctionResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ComputeProfileKept => current.Compute.WithFunctionResources(selection.Resources),
                ResolvedComputeProfile compute => compute.ToFunctionResourceDeploymentConfiguration(
                    selection.Resources),
                NamedComputeProfileUnavailable unavailable => Unavailable(
                    FunctionReference.ComputeProfile,
                    unavailable.TechnicalName),
                ComputeProfileResolutionError error => new FunctionCommandError(error),
            };
    }

    /// <summary>An accepted ID wins over a name.</summary>
    private static ComputeProfileChoice ChooseCompute(string? acceptedId, string? name) => (acceptedId, name) switch
    {
        ({ } id, _) => new AcceptedComputeProfile(id),
        (null, { } technicalName) => new NamedComputeProfile(technicalName),
        (null, null) => new DefaultComputeProfile(),
    };

    private static FunctionCommandError Unavailable(FunctionReference reference, string name) =>
        new(new FunctionReferenceUnavailable(reference, name));

    private sealed record FunctionReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string? IsolationScopeId,
        string? DeploymentTargetId,
        ComputeProfileChoice Compute
    );
}
