// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionInvocationApiTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Fact]
    public async Task History_and_manual_retry_are_tenant_scoped()
    {
        var (appId, revisionId, timer) = await CreatePromotedAppAsync();
        var failed = FunctionInvocation
            .CreateTimer(
                Data.TenantId,
                appId,
                revisionId,
                timer.TriggerId,
                "cleanup",
                timer.ScheduleVersion,
                timer.NextOccurrenceUtc,
                timer.Retry,
                timer.UpdatedAtUtc)
            .AcquireDispatchLease("dispatcher", "lease", timer.UpdatedAtUtc, timer.UpdatedAtUtc.AddMinutes(5))
            .Fail(
                "lease",
                FunctionInvocationError.Create("failed", "Failed.", retryable: false),
                timer.UpdatedAtUtc.AddSeconds(1));
        await DbContext.FunctionInvocations.InsertOneAsync(failed);
        const string otherTenant = "507f1f77bcf86cd799439012";

        var otherCaller = OtherCaller();
        var hiddenHistory = await otherCaller.Send(new GetFunctionInvocationsRequest(appId, 50, otherTenant));
        var hiddenRetry = await otherCaller.Send(
            new RetryFunctionInvocationRequest(appId, failed.Id, otherTenant, Data.User));
        Assert.IsType<FunctionAppNotFound>(
            hiddenHistory.HandlerOutcome() switch
            {
                FunctionAppNotFound notFound => notFound,
                _ => throw new InvalidOperationException("Expected a Function App not-found outcome."),
            });
        Assert.IsType<FunctionAppNotFound>(
            hiddenRetry.HandlerOutcome() switch
            {
                RetryFunctionInvocationError error => error switch
                {
                    FunctionAppNotFound notFound => notFound,
                    _ => throw new InvalidOperationException("Expected a Function App not-found outcome."),
                },
                _ => throw new InvalidOperationException("Expected a Function App retry failure outcome."),
            });

        var history = await Mediator.Send(new GetFunctionInvocationsRequest(appId, 50, Data.TenantId));
        var items = history.RequireSuccess();
        Assert.Equal(failed.Id, Assert.Single(items).Id);
        var retried = await Mediator.Send(
            new RetryFunctionInvocationRequest(appId, failed.Id, Data.TenantId, Data.User));
        var response = retried.RequireSuccess();
        Assert.Equal(2, response.NextAttemptNumber);
        var stored = await DbContext.FunctionInvocations.Find(candidate => candidate.Id == failed.Id).SingleAsync();
        Assert.Equal(FunctionInvocationState.RetryScheduled, stored.State);
        Assert.Equal("manual_retry", stored.Error?.Code);
        Assert.NotNull(failed.ExpiresAtUtc);
        Assert.Null(stored.ExpiresAtUtc);

        // The hidden retry was rejected and left nothing; the accepted retry names the invocation.
        var record = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, failed.Id),
            item => item.ActionId == "pole/function-app.invocation-retried");
        Assert.Equal(
            [("pole/function-app", appId), ("pole/function-invocation", failed.Id)],
            record.Subjects.Select(subject => (subject.Type, subject.Id)));
        Assert.Equal(Data.User.UserId, Assert.IsType<UserAuditActorRecord>(record.Actor).UserId);
        Assert.Empty(record.Changes);
    }

    [Fact]
    public async Task Invocation_stored_without_an_expiry_is_listed_and_can_be_retried_until_it_is_removed()
    {
        var (appId, revisionId, timer) = await CreatePromotedAppAsync();
        var failed = FunctionInvocation
            .CreateTimer(
                Data.TenantId,
                appId,
                revisionId,
                timer.TriggerId,
                timer.HandlerName,
                timer.ScheduleVersion,
                timer.NextOccurrenceUtc,
                timer.Retry,
                timer.UpdatedAtUtc)
            .AcquireDispatchLease("dispatcher", "lease", timer.UpdatedAtUtc, timer.UpdatedAtUtc.AddMinutes(5))
            .Fail(
                "lease",
                FunctionInvocationError.Create("failed", "Failed.", retryable: false),
                timer.UpdatedAtUtc.AddSeconds(1));
        await DbContext.FunctionInvocations.InsertOneAsync(failed);
        await DbContext.FunctionInvocations.UpdateOneAsync(
            candidate => candidate.Id == failed.Id,
            Builders<FunctionInvocation>.Update.Unset(candidate => candidate.ExpiresAtUtc));

        var history = await Mediator.Send(new GetFunctionInvocationsRequest(appId, 50, Data.TenantId));
        Assert.Equal(failed.Id, Assert.Single(history.RequireSuccess()).Id);
        var retry = new RetryFunctionInvocationRequest(appId, failed.Id, Data.TenantId, Data.User);
        Assert.Equal(2, (await Mediator.Send(retry)).RequireSuccess().NextAttemptNumber);

        await DbContext.FunctionInvocations.DeleteOneAsync(candidate => candidate.Id == failed.Id);

        var emptyHistory = await Mediator.Send(new GetFunctionInvocationsRequest(appId, 50, Data.TenantId));
        Assert.Empty(emptyHistory.RequireSuccess());
        var removed = await Mediator.Send(retry);
        Assert.IsType<FunctionInvocationNotFound>(
            removed.HandlerOutcome() switch
            {
                RetryFunctionInvocationError error => error switch
                {
                    FunctionInvocationNotFound notFound => notFound,
                    _ => throw new InvalidOperationException("Expected a Function invocation not-found outcome."),
                },
                _ => throw new InvalidOperationException("Expected a Function App retry failure outcome."),
            });
    }

    [Fact]
    public async Task Manual_retry_respects_forbid_concurrency_policy()
    {
        var (appId, revisionId, timer) = await CreatePromotedAppAsync();
        var failed = FunctionInvocation
            .CreateTimer(
                Data.TenantId,
                appId,
                revisionId,
                timer.TriggerId,
                timer.HandlerName,
                timer.ScheduleVersion,
                timer.NextOccurrenceUtc,
                timer.Retry,
                timer.UpdatedAtUtc)
            .AcquireDispatchLease("dispatcher", "failed-lease", timer.UpdatedAtUtc, timer.UpdatedAtUtc.AddMinutes(5))
            .Fail(
                "failed-lease",
                FunctionInvocationError.Create("failed", "Failed.", retryable: false),
                timer.UpdatedAtUtc.AddSeconds(1));
        var active = FunctionInvocation.CreateTimer(
            Data.TenantId,
            appId,
            revisionId,
            timer.TriggerId,
            timer.HandlerName,
            timer.ScheduleVersion,
            timer.NextOccurrenceUtc.AddMinutes(5),
            timer.Retry,
            timer.UpdatedAtUtc.AddSeconds(2));
        await DbContext.FunctionInvocations.InsertManyAsync([failed, active]);

        var result = await Mediator.Send(
            new RetryFunctionInvocationRequest(appId, failed.Id, Data.TenantId, Data.User));
        Assert.Empty(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, failed.Id));

        Assert.IsType<FunctionInvocationConcurrencyForbidden>(
            result.HandlerOutcome() switch
            {
                RetryFunctionInvocationError error => error switch
                {
                    FunctionInvocationConcurrencyForbidden conflict => conflict,
                    _ => throw new InvalidOperationException("Expected a Function invocation concurrency failure."),
                },
                _ => throw new InvalidOperationException("Expected a Function App retry failure outcome."),
            });
        var stored = await DbContext.FunctionInvocations.Find(candidate => candidate.Id == failed.Id).SingleAsync();
        Assert.Equal(FunctionInvocationState.Failed, stored.State);
    }

    [Fact]
    public async Task Usage_query_returns_only_owned_app_buckets_and_watermark()
    {
        var (appId, revisionId, timer) = await CreatePromotedAppAsync();
        var hour = FunctionUsageBucket.ToHour(timer.UpdatedAtUtc);
        var bucket = FunctionUsageBucket.Create(
                new FunctionMeterDimensions(
                    Data.TenantId,
                    appId,
                    revisionId,
                    timer.TriggerId,
                    timer.HandlerName,
                    FunctionMeterTriggerKind.Timer),
                hour) with
            {
                InvocationCount = 3,
                AttemptCount = 4,
                UpdatedAtUtc = hour.AddMinutes(5),
            };
        await DbContext.FunctionUsageBuckets.InsertOneAsync(bucket);
        var invocation = FunctionInvocation.CreateTimer(
            Data.TenantId,
            appId,
            revisionId,
            timer.TriggerId,
            timer.HandlerName,
            timer.ScheduleVersion,
            timer.NextOccurrenceUtc,
            timer.Retry,
            timer.UpdatedAtUtc);
        await DbContext.FunctionMeterEvents.InsertOneAsync(
            FunctionMeterEvent.Admitted(invocation, hour.AddMinutes(1)) with
            {
                AggregatedAtUtc = hour.AddMinutes(5),
            });

        var result = await Mediator.Send(new GetFunctionUsageRequest(appId, hour, hour.AddHours(1), Data.TenantId));

        var usage = result.RequireSuccess();
        Assert.Equal(hour.AddMinutes(5), usage.AggregatedThroughUtc);
        var returned = Assert.Single(usage.Buckets);
        Assert.Equal(3, returned.InvocationCount);
        Assert.Equal(4, returned.AttemptCount);
    }

    private async Task<(string AppId, string RevisionId, FunctionTimerState Timer)> CreatePromotedAppAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "timer-functions",
                $"timers-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
        var markReady = Services.GetRequiredService<MarkFunctionRevisionReady>();
        var promote = Services.GetRequiredService<PromoteFunctionRevision>();
        (await markReady(Data.TenantId, created.FunctionAppId, created.RevisionId)).RequireLifecycleSuccess();
        (await promote(Data.TenantId, created.FunctionAppId, created.RevisionId)).RequireLifecycleSuccess();
        var timer = await DbContext.FunctionTimerStates
            .Find(candidate => candidate.FunctionAppId == created.FunctionAppId)
            .SingleAsync();
        return (created.FunctionAppId, created.RevisionId, timer);
    }

    private static FunctionAppSpec RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "cleanup",
                1,
                new TimerFunctionTriggerRequest(
                    "*/5 * * * *",
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.FireOnce,
                    new FunctionRetryPolicy(3, [5, 30]))),
        ]);
}
