// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Mediator;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What another request does while a command runs.</summary>
internal sealed class CommandInterruption
{
    public Func<object, Task>? AfterAuthorization { get; set; }

    public Func<int, Task>? AfterPlacementRead { get; set; }
}

/// <summary>Register it last, so that it runs after the authorization and before the handler.</summary>
internal sealed class CommandInterruptionBehavior<TRequest, TResponse>(
    CommandInterruption interruption
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public async Task<MediatorResult<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (interruption.AfterAuthorization is { } interrupt)
            await interrupt(request);
        return await next();
    }
}
