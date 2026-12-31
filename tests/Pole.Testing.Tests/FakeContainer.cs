// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using DotNet.Testcontainers.Containers;

namespace Pole.Testing.Tests;

internal sealed class FakeContainer
{
    public FakeContainer()
    {
        Object = DispatchProxy.Create<IContainer, ContainerProxy>();
        ((ContainerProxy)Object).Owner = this;
    }

    public IContainer Object { get; }
    public Exception? StartFailure { get; init; }

    /// <summary>Replaces <see cref="StartFailure" /> when the start must take time.</summary>
    public Func<CancellationToken, Task>? Start { get; init; }

    /// <summary>Only the first disposal fails: the library ignores every later one.</summary>
    public Exception? DisposeFailure { get; set; }

    public int Disposals { get; set; }
}

/// <summary>IContainer is large; the helpers only start and dispose it.</summary>
public class ContainerProxy : DispatchProxy
{
    internal object Owner { get; set; } = null!;

    protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var owner = (FakeContainer)Owner;
        switch (targetMethod?.Name)
        {
            case nameof(IContainer.StartAsync):
                if (owner.Start is not null)
                    return owner.Start((CancellationToken)args![0]!);
                return owner.StartFailure is null ? Task.CompletedTask : Task.FromException(owner.StartFailure);
            case nameof(IAsyncDisposable.DisposeAsync):
                owner.Disposals++;
                return owner.DisposeFailure is null || owner.Disposals > 1
                    ? ValueTask.CompletedTask
                    : ValueTask.FromException(owner.DisposeFailure);
            default:
                throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
