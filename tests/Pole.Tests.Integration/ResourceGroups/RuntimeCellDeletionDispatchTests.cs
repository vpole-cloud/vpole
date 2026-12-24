// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceGroups.Application;
using Pole.Features.ResourceGroups.Application.Consumers;
using Pole.Features.ResourceGroups.Application.Jobs;
using Pole.Features.ResourceGroups.Events;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

public sealed class RuntimeCellDeletionDispatchTests
{
    [Fact]
    public async Task ScheduledMessage_RetainsDueSequenceAndTenant_AndSchedulingFailurePropagates()
    {
        var due = DateTime.UtcNow.AddSeconds(5);
        var request = new RuntimeCellDeletionRequestedEvent("cell", "group", 7, due, 3)
            { EventCore = EventCore.Create("tenant") };
        var scheduled = new List<(RuntimeCellDeletionRequestedEvent Request, DateTime Due)>();
        var consumer = new DeleteRuntimeCellOnDeletionRequestedConsumer(
            null!,
            (message, at) => scheduled.Add((message, at)));

        await consumer.Consume(Context(request));

        Assert.Equal((request, due), Assert.Single(scheduled));
        var failure = new InvalidOperationException("Controlled scheduler failure.");
        var failing = new DeleteRuntimeCellOnDeletionRequestedConsumer(null!, (_, _) => throw failure);
        Assert.Same(
            failure,
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.Consume(Context(request))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1_234_567)]
    [InlineData(9_999_999)]
    public void Registration_SchedulesTheProviderJobWithoutPrecedingTheDurableDue(long fractionalTicks)
    {
        var jobs = new RecordingJobs();
        using var provider = new ServiceCollection().AddSingleton<IBackgroundJobClient>(jobs)
            .AddResourceGroupsFeature(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var wholeSecond = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        var due = wholeSecond.AddTicks(fractionalTicks);
        var request = new RuntimeCellDeletionRequestedEvent("cell", "group", 7, due, 3)
            { EventCore = EventCore.Create("tenant") };

        provider.GetRequiredService<ScheduleRuntimeCellDeletionAt>()(request, due);

        var (job, state) = Assert.Single(jobs.Recorded);
        Assert.Equal(typeof(RuntimeCellDeletionJob), job.Type);
        Assert.Equal(nameof(RuntimeCellDeletionJob.ExecuteAsync), job.Method.Name);
        Assert.Same(request, job.Args[0]);
        Assert.Equal(due, request.NotBeforeUtc);
        var enqueueAt = Assert.IsType<ScheduledState>(state).EnqueueAt;
        Assert.Equal(wholeSecond.AddSeconds(fractionalTicks == 0 ? 0 : 1), enqueueAt);
        var persistedScheduleScore = JobHelper.FromTimestamp(JobHelper.ToTimestamp(enqueueAt));
        Assert.True(persistedScheduleScore >= due);
        Assert.Equal(enqueueAt, persistedScheduleScore);
    }

    [Fact]
    public async Task VerificationRetry_IsScheduledForItsDueTime()
    {
        var due = new DateTime(2026, 11, 9, 12, 0, 30, DateTimeKind.Utc);
        var request = new RuntimeCellReconciliationRequestedEvent("cell", "group", 7, due, 1)
            { EventCore = EventCore.Create("tenant") };
        var jobs = new RecordingJobs();
        using var provider = new ServiceCollection().AddSingleton<IBackgroundJobClient>(jobs)
            .AddResourceGroupsFeature(new ConfigurationBuilder().Build())
            .BuildServiceProvider();

        await new ReconcileRuntimeCellOnReconciliationRequestedConsumer(
            null!,
            provider.GetRequiredService<ScheduleRuntimeCellReconciliationAt>()).Consume(Context(request));

        var (job, state) = Assert.Single(jobs.Recorded);
        Assert.Equal(typeof(RuntimeCellReconciliationJob), job.Type);
        Assert.Same(request, job.Args[0]);
        Assert.Equal(due, Assert.IsType<ScheduledState>(state).EnqueueAt);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("1", 1)]
    [InlineData("60", 60)]
    public void HangfirePolling_BindsValidatedDefaultsAndBounds(string? configured, int expected)
    {
        using var provider = SchedulingProvider(configured);
        Assert.Equal(
            expected,
            provider.GetRequiredService<IOptions<HangfireSchedulingOptions>>().Value.SchedulePollingIntervalSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    public void HangfirePolling_RejectsInvalidBounds(string configured)
    {
        using var provider = SchedulingProvider(configured);
        Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<HangfireSchedulingOptions>>().Value);
    }

    private static ServiceProvider SchedulingProvider(string? configured)
    {
        var values = new Dictionary<string, string?>();
        if (configured is not null)
            values["Hangfire:SchedulePollingIntervalSeconds"] = configured;
        return new ServiceCollection().AddHangfireWithMongo(
                new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .BuildServiceProvider();
    }

    private static ConsumeContext<TMessage> Context<TMessage>(TMessage message)
        where TMessage : class
    {
        var context = DispatchProxy.Create<ConsumeContext<TMessage>, RequestContext>();
        ((RequestContext)context).Message = message;
        return context;
    }

    public class RequestContext : DispatchProxy
    {
        public object Message { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Message" ? Message : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class RecordingJobs : IBackgroundJobClient
    {
        public List<(Job Job, IState State)> Recorded { get; } = [];

        public string Create(Job job, IState state)
        {
            Recorded.Add((job, state));
            return Recorded.Count.ToString();
        }

        public bool ChangeState(
            string jobId,
            IState state,
            string expectedState) => throw new NotSupportedException();
    }
}
