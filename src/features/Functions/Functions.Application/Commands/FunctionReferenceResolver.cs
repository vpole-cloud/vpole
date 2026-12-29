// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.ResourceDeployments.Contracts;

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
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChangeComputeProfile changeCompute
)
{
    public async Task<ResolveFunctionReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedFunctionReferences accepted,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                tenantId,
                FunctionResourceDeployment.ResourceType,
                accepted.IsolationScopeId,
                accepted.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None,
                FunctionResourceDeployment.GatewaySourceName),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new FunctionCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        return await chooseCompute(
                new ChooseComputeProfileRequest(
                    new AcceptedComputeProfile(accepted.ComputeProfileId),
                    target.Id,
                    tenantId,
                    FunctionResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile compute => new SelectedFunctionReferences(
                    accepted.ResourceGroupId,
                    accepted.IsolationScopeId,
                    target,
                    compute),
                NamedComputeProfileUnavailable unavailable => Unavailable(unavailable.TechnicalName),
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
                NamedComputeProfileUnavailable unavailable => Unavailable(unavailable.TechnicalName),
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

    private static FunctionCommandError Unavailable(string name) =>
        new(new FunctionReferenceUnavailable(FunctionReference.ComputeProfile, name));
}
