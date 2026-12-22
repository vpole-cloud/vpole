// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Pole.Mediator;

/// <summary>
///     Finds the typed pipeline for a request whose type is known only at run time.
///     Cached pipelines are shared by all scopes, so they must stay stateless.
/// </summary>
internal abstract class RequestPipeline<TResponse>
    where TResponse : notnull
{
    private static readonly ConcurrentDictionary<Type, RequestPipeline<TResponse>> Pipelines = new();

    public static RequestPipeline<TResponse> For(Type requestType) => Pipelines.GetOrAdd(
        requestType,
        static type => (RequestPipeline<TResponse>)Activator.CreateInstance(
            typeof(RequestPipeline<,>).MakeGenericType(type, typeof(TResponse)))!);

    public abstract Task<MediatorResult<TResponse>> Send(
        IServiceProvider sp,
        IMediatorRequest<TResponse> request,
        CancellationToken cancellationToken);
}

internal sealed class RequestPipeline<TRequest, TResponse> : RequestPipeline<TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public override Task<MediatorResult<TResponse>> Send(
        IServiceProvider sp,
        IMediatorRequest<TResponse> request,
        CancellationToken cancellationToken)
    {
        var typedRequest = (TRequest)request;
        var handler = sp.GetService<IMediatorOutcomeHandler<TRequest, TResponse>>() ??
            throw new InvalidOperationException(
                $"No mediator handler is registered for request '{typeof(TRequest).FullName}'.");

        // The async lambda gives behaviors a faulted task when the handler throws before returning its own.
        RequestHandlerDelegate<TResponse> next = async () => await handler.HandleAsync(typedRequest, cancellationToken);

        foreach (var behavior in sp.GetServices<IPipelineBehavior<TRequest, TResponse>>().Reverse())
        {
            var currentNext = next;
            next = () => behavior.Handle(typedRequest, currentNext, cancellationToken);
        }

        return next();
    }
}
