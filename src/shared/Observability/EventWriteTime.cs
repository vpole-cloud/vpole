// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using MassTransit;

namespace Pole.Observability;

/// <summary>
///     When the outbox wrote the event that the current consumer handles. It exists only to measure delays: nothing may
///     decide anything from it, and a missing or unreadable value means that the delay is not measured.
/// </summary>
public static class EventWriteTime
{
    public const string Header = "X-Pole-Event-Written-At";

    private static readonly AsyncLocal<DateTimeOffset?> CurrentValue = new();

    public static DateTimeOffset? Current => CurrentValue.Value;

    /// <summary>
    ///     MassTransit copies the headers of a handled message to the messages that its consumer publishes. The value
    ///     therefore names the message it belongs to, and any other message that carries it has no write time.
    /// </summary>
    public static void SetHeader(SendContext context, DateTimeOffset writtenAt)
    {
        // Unix milliseconds, because a serializer can turn a date string into another type on the way.
        if (context.MessageId is { } messageId)
            context.Headers.Set(
                Header,
                string.Create(CultureInfo.InvariantCulture, $"{writtenAt.ToUnixTimeMilliseconds()}/{messageId:N}"));
    }

    internal static DateTimeOffset? Read(MessageContext context) =>
        context.MessageId is { } messageId && context.Headers.TryGetHeader(Header, out var value) &&
        value?.ToString()?.Split('/') is [var time, var owner] && owner == messageId.ToString("N") && long.TryParse(
            time,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var milliseconds) && milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;

    /// <summary>Sets the time for the current async operation and restores the previous value when disposed.</summary>
    public static IDisposable Push(DateTimeOffset? writtenAt)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = writtenAt;
        return new RestoreScope(previous);
    }

    private sealed class RestoreScope(
        DateTimeOffset? previous
    ) : IDisposable
    {
        public void Dispose() => CurrentValue.Value = previous;
    }
}

/// <summary>
///     Makes the write time of the handled event available to its consumers. Every message sets its own value, also when
///     it has none, so it never sees the time of another message.
/// </summary>
public sealed class EventWriteTimeConsumeFilter<T> : IFilter<ConsumeContext<T>>
    where T : class
{
    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        using var scope = EventWriteTime.Push(EventWriteTime.Read(context));
        await next.Send(context);
    }

    public void Probe(ProbeContext context)
    {
        context.CreateFilterScope("event-write-time-consume");
    }
}
