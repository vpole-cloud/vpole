// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Outbox.Application;
using Pole.Observability;
using Xunit;

namespace Pole.Tests.Integration.Observability;

public sealed class EventWriteTimeTests
{
    private static readonly DateTime WrittenAtUtc = new DateTime(2026, 12, 25, 9, 30, 0, DateTimeKind.Utc)
        .AddMilliseconds(123);

    [Fact]
    public async Task TheOutboxWriteTimeReachesTheConsumerButNotAMessageThatTheConsumerPublishes()
    {
        await using var bus = await TestBus.StartAsync();

        await bus.PublishAsync(async scope =>
            await new MassTransitOutboxPublisher(scope.GetRequiredService<IPublishEndpoint>()).PublishAsync(
                new SourceMessage("outbox"),
                typeof(SourceMessage),
                WrittenAtUtc,
                CancellationToken.None));

        Assert.Equal(new DateTimeOffset(WrittenAtUtc), await bus.Received<SourceMessage>());
        Assert.Null(await bus.Received<DerivedMessage>());
        Assert.Null(EventWriteTime.Current);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1766655000123")]
    [InlineData("1766655000123/another-message")]
    [InlineData("/{id}")]
    [InlineData("yesterday/{id}")]
    [InlineData("2026-12-25T09:30:00Z/{id}")]
    [InlineData("-1/{id}")]
    [InlineData("253402300800000/{id}")]
    [InlineData("99999999999999999999999999/{id}")]
    public async Task AMissingOrUnreadableTimeIsIgnoredAndTheMessageIsStillHandled(string? header)
    {
        await using var bus = await TestBus.StartAsync();

        await bus.PublishAsync(scope => scope.GetRequiredService<IPublishEndpoint>()
            .Publish(
                new SourceMessage("manual"),
                context =>
                {
                    if (header is not null)
                        context.Headers.Set(
                            EventWriteTime.Header,
                            header.Replace("{id}", context.MessageId!.Value.ToString("N"), StringComparison.Ordinal));
                }));

        Assert.Null(await bus.Received<SourceMessage>());
    }

    private sealed record SourceMessage(
        string Value
    );

    private sealed record DerivedMessage(
        string Value
    );

    private sealed class SourceConsumer(
        Received received
    ) : IConsumer<SourceMessage>
    {
        public async Task Consume(ConsumeContext<SourceMessage> context)
        {
            received.Set<SourceMessage>(EventWriteTime.Current);
            await context.Publish(new DerivedMessage(context.Message.Value));
        }
    }

    private sealed class DerivedConsumer(
        Received received
    ) : IConsumer<DerivedMessage>
    {
        public Task Consume(ConsumeContext<DerivedMessage> context)
        {
            received.Set<DerivedMessage>(EventWriteTime.Current);
            return Task.CompletedTask;
        }
    }

    private sealed class Received
    {
        private readonly ConcurrentDictionary<Type, TaskCompletionSource<DateTimeOffset?>> values = new();

        public void Set<T>(DateTimeOffset? value) => Source<T>().TrySetResult(value);

        public Task<DateTimeOffset?> Get<T>() => Source<T>().Task.WaitAsync(TimeSpan.FromSeconds(10));

        private TaskCompletionSource<DateTimeOffset?> Source<T>() => values.GetOrAdd(
            typeof(T),
            _ => new TaskCompletionSource<DateTimeOffset?>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class TestBus(
        ServiceProvider provider
    ) : IAsyncDisposable
    {
        public static async Task<TestBus> StartAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<Received>();
            services.AddMassTransit(configurator =>
            {
                configurator.AddConsumer<SourceConsumer>();
                configurator.AddConsumer<DerivedConsumer>();
                configurator.UsingInMemory((context, cfg) =>
                {
                    cfg.UseConsumeFilter(typeof(EventWriteTimeConsumeFilter<>), context);
                    cfg.ConfigureEndpoints(context);
                });
            });
            var provider = services.BuildServiceProvider(validateScopes: true);
            await provider.GetRequiredService<IBusControl>().StartAsync();
            return new TestBus(provider);
        }

        public async Task PublishAsync(Func<IServiceProvider, Task> publish)
        {
            await using var scope = provider.CreateAsyncScope();
            await publish(scope.ServiceProvider);
        }

        public Task<DateTimeOffset?> Received<T>() => provider.GetRequiredService<Received>().Get<T>();

        public async ValueTask DisposeAsync()
        {
            await provider.GetRequiredService<IBusControl>().StopAsync();
            await provider.DisposeAsync();
        }
    }
}
