// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.ASP.Helpers;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Contracts.HttpMapping;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Contracts.HttpMapping;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Contracts.HttpMapping;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Contracts.HttpMapping;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Contracts.HttpMapping;

namespace Pole.Features.Functions.Application.Common;

public static class FunctionAppHttpMappings
{
    private static HttpProblem MapSecretBindingRemovalRequired(FunctionSecretBindingRemovalRequired error) => Conflict(
        "function-apps.secret-bindings-removal-required",
        "Remove Git-owned Secret bindings before deleting the Function App",
        error.FunctionAppId);

    private static HttpProblem MapGitOwned(FunctionAppGitOwnedConfiguration error) => Conflict(
        "function-apps.git-owned",
        "Function App configuration is managed by GitOps",
        error.FunctionAppId);

    private static HttpProblem MapConfigurationUnavailable(FunctionAppConfigurationUnavailable error) => Conflict(
        "function-apps.configuration-unavailable",
        "The latest accepted Function configuration is unavailable",
        error.FunctionAppId);

    public static HttpProblem MapSecretReferenceRejected(FunctionSecretReferenceRejected _) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("function-apps.secret-reference-unavailable"),
        "Function Secret references are not available or authorized",
        "function-apps.secret-reference-unavailable");

    public static HttpProblem MapNotFound(FunctionAppNotFound error) => new(
        (int)HttpStatusCode.NotFound,
        PoleProblemTypeId.FromCode(FunctionAppGroupLocator.NotFound.Code),
        FunctionAppGroupLocator.NotFound.Title,
        FunctionAppGroupLocator.NotFound.Code,
        extensions: new Dictionary<string, object>
        {
            [FunctionAppGroupLocator.NotFound.ResourceIdName] = error.FunctionAppId,
        });

    private static HttpProblem MapPendingRevision(FunctionAppHasPendingRevision error) => Conflict(
        "function-apps.pending-revision.exists",
        "Function App already has a pending revision",
        error.FunctionAppId);

    private static HttpProblem MapResourceDeploymentMissing(FunctionAppResourceDeploymentMissing error) => Conflict(
        "function-apps.resource-deployment.missing",
        "Function App resource deployment is unavailable",
        error.FunctionAppId);

    private static HttpProblem MapRevisionChanged(FunctionAppRevisionChanged error) => Conflict(
        "function-apps.revision-changed",
        "Function App revision changed concurrently",
        error.FunctionAppId);

    private static HttpProblem MapDeletionChanged(FunctionAppDeletionChanged error) => Conflict(
        "function-apps.deletion-changed",
        "Function App state changed concurrently",
        error.FunctionAppId);

    public static HttpProblem MapCommandError(FunctionCommandError error) => error switch
    {
        FunctionAppNameNotFound missing => Problem(
            HttpStatusCode.NotFound,
            FunctionAppGroupLocator.NotFound.Code,
            FunctionAppGroupLocator.NotFound.Title,
            ("name", missing.Name)),
        FunctionAppNameTaken taken => Problem(
            HttpStatusCode.Conflict,
            "function-apps.name-already-exists",
            "Function App name already exists in this tenant",
            ("name", taken.Name)),
        FunctionRouteTaken taken => Problem(
            HttpStatusCode.Conflict,
            "function-apps.route-already-exists",
            "Function route is already used",
            ("functionRoute", taken.FunctionRoute)),
        FunctionReferenceUnavailable unavailable => MapReferenceUnavailable(unavailable),
        FunctionSecretReferenceRejected rejected => MapSecretReferenceRejected(rejected),
        DeploymentTargetNewWorkloadAdmissionError target => DeploymentTargetContractHttpMappings
            .MapNewWorkloadAdmissionError(target),
        ComputeProfileResolutionError compute => ComputeProfileContractHttpMappings.MapResolutionError(compute),
        ResourceRegistrationMutationError registration =>
            ResourceGroupContractHttpMappings.MapRegistrationMutationError(registration),
        CreateResourceDeploymentError placement => ResourceDeploymentContractHttpMappings.MapDeploymentError(placement),
        ResourceDeploymentMutationError placement => ResourceDeploymentContractHttpMappings.MapMutationError(placement),
        FunctionAppVersionChanged changed => Problem(
            HttpStatusCode.PreconditionFailed,
            "function-apps.version-changed",
            "Function App changed after you read it",
            ("functionAppId", changed.FunctionAppId)),
        FunctionAppRevisionChanged changed => MapRevisionChanged(changed),
        FunctionAppHasPendingRevision pending => MapPendingRevision(pending),
        FunctionAppIsDeleting deleting => Conflict(
            "function-apps.not-enabled",
            "Function App is being deleted",
            deleting.FunctionAppId),
        FunctionAppConfigurationUnavailable unavailable => MapConfigurationUnavailable(unavailable),
        FunctionAppResourceDeploymentMissing missing => MapResourceDeploymentMissing(missing),
        FunctionAppGitOwnedConfiguration owned => MapGitOwned(owned),
        FunctionAppConnectionsNotConfirmed unconfirmed => Conflict(
            "function-apps.connections-not-confirmed",
            "Read and confirm the connections that this deletion removes",
            unconfirmed.FunctionAppId),
        FunctionSecretBindingRemovalRequired bindings => MapSecretBindingRemovalRequired(bindings),
        FunctionAppDeletionChanged changed => MapDeletionChanged(changed),
        QuotaExecutionError quota => QuotaContractHttpMappings.MapExecutionError(quota),
        ActorDeclined declined => ActorHttpProblemMappings.MapActorDeclined(declined),
    };

    private static HttpProblem MapReferenceUnavailable(FunctionReferenceUnavailable unavailable) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "function-apps.reference-unavailable",
        "The Function App refers to something that does not exist or that it cannot use",
        ("field", unavailable.Reference switch
        {
            FunctionReference.IsolationScope => "placement.isolationScope",
            FunctionReference.ComputeProfile => "placement.computeProfile",
            _ => throw new ArgumentOutOfRangeException(nameof(unavailable)),
        }),
        ("name", unavailable.Name));

    private static HttpProblem Problem(
        HttpStatusCode status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        (int)status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));

    private static HttpProblem Conflict(
        string code,
        string title,
        string functionAppId) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: new Dictionary<string, object>
        {
            ["functionAppId"] = functionAppId,
        });

    public static HttpProblem MapRetryError(RetryFunctionInvocationError error) => error switch
    {
        FunctionAppNotFound notFound => MapNotFound(notFound),
        FunctionInvocationNotFound notFound => new HttpProblem(
            (int)HttpStatusCode.NotFound,
            PoleProblemTypeId.FromCode("function-apps.invocation.not-found"),
            "Function invocation not found",
            "function-apps.invocation.not-found",
            extensions: new Dictionary<string, object>
            {
                ["invocationId"] = notFound.InvocationId,
            }),
        FunctionInvocationNotRetryable rejected => InvocationConflict(
            "function-apps.invocation.not-retryable",
            "Only a failed Function invocation can be retried",
            rejected.InvocationId),
        FunctionInvocationRevisionNoLongerActive rejected => InvocationConflict(
            "function-apps.invocation.revision-not-active",
            "Only an invocation from the active Function revision can be retried",
            rejected.InvocationId),
        FunctionInvocationTimerNoLongerActive rejected => InvocationConflict(
            "function-apps.invocation.timer-not-active",
            "The invocation timer is no longer active",
            rejected.InvocationId),
        FunctionInvocationConcurrencyForbidden rejected => InvocationConflict(
            "function-apps.invocation.concurrency-forbidden",
            "The timer concurrency policy forbids overlapping invocations",
            rejected.InvocationId),
        FunctionInvocationTimerChanged rejected => InvocationConflict(
            "function-apps.invocation.timer-changed",
            "The timer state changed concurrently",
            rejected.InvocationId),
        FunctionInvocationAppChanged rejected => Conflict(
            "function-apps.invocation.app-changed",
            "The Function App state changed concurrently",
            rejected.FunctionAppId),
        FunctionInvocationChanged rejected => InvocationConflict(
            "function-apps.invocation.changed",
            "Function invocation state changed concurrently",
            rejected.InvocationId),
    };

    public static HttpProblem MapStartError(StartFunctionInvocationError error) => error switch
    {
        FunctionAppNotFound notFound => MapNotFound(notFound),
        FunctionHasNoActiveRevision rejected => Conflict(
            "function-apps.run.no-active-revision",
            "The Function App has no active revision",
            rejected.FunctionAppId),
        FunctionHandlerNotFound notFound => Problem(
            HttpStatusCode.NotFound,
            "function-apps.handler.not-found",
            "The active Function revision has no handler with this name",
            ("handlerName", notFound.HandlerName)),
        FunctionHandlerIsNotTimer rejected => Problem(
            HttpStatusCode.Conflict,
            "function-apps.run.not-a-timer",
            "Only a handler with a timer can be run",
            ("handlerName", rejected.HandlerName)),
        FunctionTimerNotActive rejected => Problem(
            HttpStatusCode.Conflict,
            "function-apps.run.timer-not-active",
            "The timer is not active",
            ("handlerName", rejected.HandlerName)),
        FunctionTimerOverlapForbidden rejected => Problem(
            HttpStatusCode.Conflict,
            "function-apps.run.concurrency-forbidden",
            "The timer forbids overlapping runs, and one is not finished",
            ("handlerName", rejected.HandlerName)),
        FunctionInvocationAlreadyStarted rejected => InvocationConflict(
            "function-apps.run.already-requested",
            "A run that a person started is not finished",
            rejected.InvocationId),
    };

    private static HttpProblem InvocationConflict(
        string code,
        string title,
        string invocationId) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: new Dictionary<string, object>
        {
            ["invocationId"] = invocationId,
        });
}
