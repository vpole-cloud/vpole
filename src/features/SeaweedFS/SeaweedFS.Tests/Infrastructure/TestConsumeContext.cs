// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using MassTransit;

namespace Pole.Features.SeaweedFS.Tests.Infrastructure;

/// <summary>Supplies only the message and token a consumer may use; any other access fails.</summary>
public class TestConsumeContext : DispatchProxy
{
    private object _message = null!;

    public static ConsumeContext<T> Create<T>(T message)
        where T : class
    {
        var context = Create<ConsumeContext<T>, TestConsumeContext>();
        ((TestConsumeContext)(object)context)._message = message;
        return context;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "get_Message" => _message,
        "get_CancellationToken" => CancellationToken.None,
        _ => throw new NotSupportedException(method.Name)
    };
}
