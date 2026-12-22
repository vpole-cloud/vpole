// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Users.Application.AccountSetup;
using Pole.Features.Users.Application.Identity;
using Pole.Features.Users.Events;

namespace Pole.Features.Users.Application.Consumers;

public sealed class SendAccountSetupConsumer(
    IIdentityProvider identityProvider,
    AccountSetupLinks links
) : IConsumer<AccountSetupRequestedEvent>
{
    public Task Consume(ConsumeContext<AccountSetupRequestedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public async Task Handle(AccountSetupRequestedEvent message, CancellationToken cancellationToken = default)
    {
        var outcome = await identityProvider.SendAccountSetupAsync(
            new SendAccountSetupRequest(message.UserId, links.Console()),
            cancellationToken);
        // Throwing makes the bus retry; the request creates nothing, so a retry can only repeat the email.
        if (outcome is AccountSetupEmailUnavailable)
            throw new HttpRequestException("The identity provider did not send the account setup email.");
    }
}

public sealed class SendAccountSetupConsumerDefinition : ConsumerDefinition<SendAccountSetupConsumer>
{
    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<SendAccountSetupConsumer> consumerConfigurator,
        IRegistrationContext context) => endpointConfigurator.UseMessageRetry(retry =>
    {
        retry.Ignore<OperationCanceledException>();
        retry.Ignore<InvalidOperationException>();
        retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    });
}
