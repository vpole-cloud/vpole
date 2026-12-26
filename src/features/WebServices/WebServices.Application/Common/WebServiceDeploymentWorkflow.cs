// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;

namespace Pole.Features.WebServices.Application.Common;

/// <summary>
///     Maps the contract-owned physical deployment snapshots into the logical WebService
///     workflow. It deliberately performs no I/O: handlers resolve/fence providers in bulk,
///     then use these deterministic values for quota, releases, and exact mutations.
/// </summary>
internal static class WebServiceDeploymentWorkflow
{
    public static bool IsDesiredPlacement(PlacementSummaryDto deployment) =>
        deployment.DesiredOperation != ResourceDeploymentDesiredOperation.Delete &&
        deployment.Status != ResourceDeploymentStatus.Deleted;

    public static WebServiceQuotaInput ToQuotaInput(PlacementSummaryDto deployment, WebServiceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        return WebServiceQuotaInput.Create(
            deployment.Compute.Requests.CpuMillis,
            deployment.Compute.Requests.MemoryMi,
            spec,
            deployment.FixedReplicas);
    }

    public static WebServiceQuotaInput ToQuotaInput(
        ResourceDeploymentComputeConfiguration compute,
        int fixedReplicas,
        WebServiceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(compute);
        return WebServiceQuotaInput.Create(compute.Requests.CpuMillis, compute.Requests.MemoryMi, spec, fixedReplicas);
    }

    public static WebServiceReleaseDeployment ToReleaseDeployment(PlacementSummaryDto deployment)
    {
        var outcome = InitialOutcome(deployment);
        return new WebServiceReleaseDeployment(
            deployment.DeploymentId,
            deployment.DeploymentTargetId,
            deployment.ResourceRevision,
            deployment.DesiredGeneration,
            outcome,
            CompletedAtUtc: null,
            FailureCode: outcome is WebServiceReleaseDeploymentOutcome.Failed ? deployment.FailureCode : null,
            FailureMessage: null);
    }

    public static WebServiceDesiredDeploymentSnapshot ToEventDeployment(PlacementSummaryDto deployment) => new(
        deployment.DeploymentId,
        deployment.DeploymentTargetId,
        deployment.ResourceRevision,
        deployment.DesiredGeneration,
        deployment.Ingress?.Hostnames ?? ImmutableList<string>.Empty);

    public static ResourceDeploymentSetApplyItem ToSetApplyItem(PlacementSummaryDto deployment) => new(
        deployment.DeploymentId,
        deployment.DeploymentRevision,
        deployment.Compute.Profile,
        new PreserveIngress());

    public static ResourceDeploymentIngressConfiguration WithHostnames(
        PlacementSummaryDto deployment,
        IEnumerable<string> hostnames)
    {
        ArgumentNullException.ThrowIfNull(hostnames);
        var ingress = deployment.Ingress ?? throw new InvalidOperationException(
            "A public web service deployment must have a resolved ingress snapshot.");
        return ResourceDeploymentIngressConfiguration.Create(
            ingress.IngressClassName,
            ingress.ClusterIssuerName,
            ingress.PublicBaseDomain,
            hostnames.Order(StringComparer.Ordinal));
    }

    /// <summary>A failure that is retried, by itself or by hand, can still complete this release.</summary>
    private static WebServiceReleaseDeploymentOutcome InitialOutcome(PlacementSummaryDto deployment) =>
        deployment.Status switch
        {
            ResourceDeploymentStatus.Applied when deployment.ObservedGeneration >= deployment.DesiredGeneration =>
                WebServiceReleaseDeploymentOutcome.Succeeded,
            ResourceDeploymentStatus.Failed when !deployment.Retryable => WebServiceReleaseDeploymentOutcome.Failed,
            _ => WebServiceReleaseDeploymentOutcome.Pending,
        };

    internal static DeploymentTargetPublicIngressAdmissionError ToAdmissionError(
        DeploymentTargetPublicIngressAdmissionResult outcome) => outcome switch
    {
        DeploymentTargetPublicIngressDto => throw new InvalidOperationException(
            "Public ingress admission returned an inconsistent result."),
        DeploymentTargetNotFound error => error,
        DeploymentTargetDisabled error => error,
        DeploymentTargetDeletionRequested error => error,
        DeploymentTargetNewWorkloadsDisabled error => error,
        NoDeploymentTargetAcceptsPublicWorkloads error => error,
        DeploymentTargetPublicIngressUnavailable error => error,
    };
}
