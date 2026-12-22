// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Mediator;

public sealed class Mediator(
    IServiceProvider sp
) : IMediator
{
    public async Task<MediatorResult<TResponse>> Send<TResponse>(
        IMediatorRequest<TResponse> request,
        CancellationToken cancellationToken = default)
        where TResponse : notnull
    {
        ArgumentNullException.ThrowIfNull(request);

        return await RequestPipeline<TResponse>.For(request.GetType()).Send(sp, request, cancellationToken);
    }
}
