// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Runtime.Consumers;

/// <summary>A temporary Kubernetes error stopped the start, and the same message is handled again soon.</summary>
public sealed class FunctionRevisionStartInterruptedException(
    FunctionRevisionFailure failure
) : Exception($"The Function revision could not start ({failure.Code}): {failure.Message}");

/// <summary>
///     Repeats a start after a short temporary error, so that it does not wait for the next periodic verification.
///     Other exceptions are not repeated.
/// </summary>
public sealed class FunctionRevisionCreatedConsumerDefinition : ConsumerDefinition<FunctionRevisionCreatedConsumer>
{
    private static readonly TimeSpan[] Delays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<FunctionRevisionCreatedConsumer> consumerConfigurator,
        IRegistrationContext context) => Retry(endpointConfigurator, Delays);

    /// <param name="endpoint">The endpoint of the consumer.</param>
    /// <param name="delays">One delay for each repeated attempt; tests use shorter ones.</param>
    public static void Retry(IReceiveEndpointConfigurator endpoint, IReadOnlyCollection<TimeSpan> delays)
    {
        if (delays.Count != Delays.Length)
            throw new ArgumentException($"Expected {Delays.Length} delays.", nameof(delays));
        endpoint.UseMessageRetry(retry =>
        {
            retry.Handle<FunctionRevisionStartInterruptedException>();
            retry.Intervals([.. delays]);
        });
    }

    /// <summary>
    ///     Whether an interrupted attempt is followed by another one. The last attempt stores the failed check instead,
    ///     so a waiting revision leaves no message in the error queue.
    /// </summary>
    public static bool RetriesAgain(ConsumeContext context) => context.GetRetryAttempt() < Delays.Length;
}
