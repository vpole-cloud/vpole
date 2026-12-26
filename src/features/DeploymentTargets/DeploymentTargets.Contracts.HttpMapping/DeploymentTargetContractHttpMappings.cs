// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.ASP.Helpers;

namespace Pole.Features.DeploymentTargets.Contracts.HttpMapping;

public static class DeploymentTargetContractHttpMappings
{
    public static IReadOnlyList<HttpProblemMapping> All { get; } = Array.AsReadOnly<HttpProblemMapping>(
    [
        HttpProblemMapping.For<DeploymentTargetLookupError>(MapLookupError),
        HttpProblemMapping.For<DefaultDeploymentTargetLookupError>(MapDefaultLookupError),
        HttpProblemMapping.For<DefaultDeploymentTargetWorkloadAdmissionError>(MapDefaultWorkloadAdmissionError),
        HttpProblemMapping.For<DeploymentTargetWorkloadAdmissionError>(MapWorkloadAdmissionError),
        HttpProblemMapping.For<DeploymentTargetNewWorkloadAdmissionError>(MapNewWorkloadAdmissionError),
        HttpProblemMapping.For<DeploymentTargetReferenceChangeRejected>(MapReferenceChangeRejected),
        HttpProblemMapping.For<DeploymentTargetPublicIngressAdmissionError>(MapPublicIngressAdmissionError),
        HttpProblemMapping.For<DeploymentTargetDomainReservationAdmissionError>(MapDomainReservationAdmissionError),
    ]);

    public static HttpProblem MapNotFound(DeploymentTargetNotFound error) =>
        MapLookupError(new DeploymentTargetLookupError(error));

    private static HttpProblem MapLookupError(DeploymentTargetLookupError error) => error switch
    {
        DeploymentTargetNotFound notFound => ForTarget(
            HttpStatusCode.NotFound,
            "Deployment target not found",
            "deployment-targets.not-found",
            notFound.DeploymentTargetId),
    };

    private static HttpProblem MapDefaultLookupError(DefaultDeploymentTargetLookupError error) => error switch
    {
        DefaultDeploymentTargetNotConfigured => Problem(
            HttpStatusCode.Conflict,
            "deployment-targets.default-not-configured",
            "The default deployment target is not configured"),
    };

    private static HttpProblem MapDefaultWorkloadAdmissionError(DefaultDeploymentTargetWorkloadAdmissionError error) =>
        error switch
        {
            DefaultDeploymentTargetNotConfigured => Problem(
                HttpStatusCode.Conflict,
                "deployment-targets.default-not-configured",
                "The default deployment target is not configured"),
            DeploymentTargetDisabled or DeploymentTargetDeletionRequested or DeploymentTargetNewWorkloadsDisabled =>
                NewWorkloadsUnavailable(),
        };

    public static HttpProblem MapNewWorkloadAdmissionError(DeploymentTargetNewWorkloadAdmissionError error) =>
        error switch
        {
            DeploymentTargetWorkloadAdmissionError workload => MapWorkloadAdmissionError(workload),
            NoDeploymentTargetAcceptsWorkloads => NewWorkloadsUnavailable(),
            DeploymentTargetRequiredCapabilitiesUnavailable unavailable => Problem(
                HttpStatusCode.UnprocessableEntity,
                "deployment-targets.required-capabilities-unavailable",
                "The cluster does not support this kind of application",
                ("requiredCapabilities", unavailable.RequiredCapabilities.ToString())),
        };

    public static HttpProblem MapWorkloadAdmissionError(DeploymentTargetWorkloadAdmissionError error) => error switch
    {
        DeploymentTargetNotFound => ClusterNotFound(),
        DeploymentTargetDisabled or DeploymentTargetDeletionRequested or DeploymentTargetNewWorkloadsDisabled =>
            NewWorkloadsUnavailable(),
    };

    public static HttpProblem MapReferenceChangeRejected(DeploymentTargetReferenceChangeRejected rejected) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("deployment-targets.reference-change-rejected"),
        "Deployment target rejected the reference change",
        "deployment-targets.reference-change-rejected",
        extensions: new Dictionary<string, object>
        {
            ["deploymentTargetIds"] = rejected.DeploymentTargetIds,
            ["ownerType"] = rejected.Owner.Type,
            ["ownerId"] = rejected.Owner.Id,
        });

    public static HttpProblem MapPublicIngressAdmissionError(DeploymentTargetPublicIngressAdmissionError error) =>
        error switch
        {
            DeploymentTargetNotFound => ClusterNotFound(),
            DeploymentTargetDisabled or DeploymentTargetDeletionRequested or DeploymentTargetNewWorkloadsDisabled =>
                NewWorkloadsUnavailable(),
            NoDeploymentTargetAcceptsPublicWorkloads => Problem(
                HttpStatusCode.Conflict,
                "deployment-targets.public-workloads-unavailable",
                "The cluster does not take public applications"),
            DeploymentTargetPublicIngressUnavailable => PublicAccessUnavailable(),
        };

    public static HttpProblem MapDomainReservationAdmissionError(
        DeploymentTargetDomainReservationAdmissionError error) => error switch
    {
        DeploymentTargetNotFound => ClusterNotFound(),
        NoDeploymentTargetAcceptsWorkloads or DeploymentTargetDisabled or DeploymentTargetDeletionRequested
            or DeploymentTargetNewWorkloadsDisabled => NewWorkloadsUnavailable(),
        DeploymentTargetPublicIngressUnavailable => PublicAccessUnavailable(),
    };

    /// <summary>
    ///     One answer for every cause. A tenant learns that the cluster takes nothing new; the cause belongs to the
    ///     platform API.
    /// </summary>
    public static HttpProblem NewWorkloadsUnavailable() => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("deployment-targets.new-workloads-unavailable"),
        "New applications are paused",
        "deployment-targets.new-workloads-unavailable",
        "The cluster does not take new applications at the moment. What already runs keeps running. " +
        "A platform administrator can see the cause.");

    /// <summary>These answers go to tenants, so they do not name the target.</summary>
    private static HttpProblem ClusterNotFound() => Problem(
        HttpStatusCode.NotFound,
        "deployment-targets.not-found",
        "The cluster was not found");

    private static HttpProblem PublicAccessUnavailable() => Problem(
        HttpStatusCode.UnprocessableEntity,
        "deployment-targets.public-ingress-unavailable",
        "The cluster has no public access");

    private static HttpProblem ForTarget(
        HttpStatusCode statusCode,
        string title,
        string code,
        string deploymentTargetId) => new(
        (int)statusCode,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: new Dictionary<string, object>
        {
            ["deploymentTargetId"] = deploymentTargetId,
        });

    private static HttpProblem Problem(
        HttpStatusCode statusCode,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        (int)statusCode,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));
}
