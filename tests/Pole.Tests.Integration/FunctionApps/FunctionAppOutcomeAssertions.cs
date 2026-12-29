// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Quotas.Contracts;
using Pole.Mediator;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.FunctionApps;

internal static class FunctionAppOutcomeAssertions
{
    /// <summary>What the API answers for a created app: it always has a first revision and a placement.</summary>
    public static CreateFunctionAppResponse RequireCreated(this MediatorResult<FunctionCommandOutcome> result)
    {
        var saved = result.RequireSuccess();
        return new CreateFunctionAppResponse(
            saved.FunctionAppId,
            saved.RevisionId!,
            saved.RevisionNumber,
            saved.Placement!);
    }

    public static FunctionAppSaved RequireSuccess(this MediatorResult<FunctionCommandOutcome> result) =>
        result.HandlerOutcome() switch
        {
            FunctionAppSaved saved => saved,
            FunctionCommandError error => throw UnexpectedFailure(error.Value!),
        };

    public static RetryFunctionInvocationResponse RequireSuccess(
        this MediatorResult<RetryFunctionInvocationOutcome> result) => result.HandlerOutcome() switch
    {
        RetryFunctionInvocationResponse response => response,
        RetryFunctionInvocationError error => throw UnexpectedFailure(error),
    };

    public static IReadOnlyList<FunctionInvocationDto> RequireSuccess(
        this MediatorResult<GetFunctionInvocationsOutcome> result) => result.HandlerOutcome() switch
    {
        IReadOnlyList<FunctionInvocationDto> response => response,
        FunctionAppNotFound error => throw UnexpectedFailure(error),
    };

    public static FunctionUsageResponse RequireSuccess(this MediatorResult<GetFunctionUsageOutcome> result) =>
        result.HandlerOutcome() switch
        {
            FunctionUsageResponse response => response,
            FunctionAppNotFound error => throw UnexpectedFailure(error),
        };

    public static FunctionRevisionLifecycleCompleted RequireLifecycleSuccess(
        this FunctionRevisionLifecycleOutcome outcome) =>
        Assert.IsType<FunctionRevisionLifecycleCompleted>(outcome.LifecycleValue());

    public static object LifecycleValue(this FunctionRevisionLifecycleOutcome outcome) => outcome switch
    {
        FunctionRevisionLifecycleCompleted value => value,
        FunctionAppNotFound value => value,
        FunctionAppIsNotEnabled value => value,
        FunctionRevisionNotFound value => value,
        FunctionRevisionNotProvisioning value => value,
        FunctionRevisionNotReady value => value,
        FunctionRevisionNotDraining value => value,
        FunctionRevisionNotPending value => value,
        FunctionRevisionConcurrencyConflict value => value,
        FunctionAppConcurrencyConflict value => value,
        FunctionRouteBindingUnavailable value => value,
        FunctionRevisionHasDurableInvocations value => value,
        QuotaExecutionError value => value,
    };

    public static TOutcome HandlerOutcome<TOutcome>(this MediatorResult<TOutcome> result)
        where TOutcome : notnull => result.Match(
        outcome => outcome,
        rejected => throw new XunitException(
            $"Expected a Function App handler outcome, but the pipeline returned " +
            $"'{rejected.Reason.GetType().Name}'."));

    private static XunitException UnexpectedFailure(object error) => new(
        $"Expected a successful Function App outcome, but received '{error.GetType().Name}'.");
}
