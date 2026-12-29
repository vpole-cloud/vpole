// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Features.GitOps.Contracts;

namespace Pole.Tests.Integration.GitOps;

/// <summary>Runs a step of a test between the plan of a Git operation and its command.</summary>
internal sealed class CommandsAfterPlan(
    IGitOperationCommands inner,
    Func<GitOperation, Task> afterPlan,
    Action<GitOperation, GitOperationResult>? finished
) : IGitOperationCommands
{
    public async Task<GitOperationResult> RunAsync(
        GitOperation operation,
        Func<CancellationToken, Task<GitOperationResult>> command,
        CancellationToken ct)
    {
        await afterPlan(operation);
        var result = await inner.RunAsync(operation, command, ct);
        finished?.Invoke(operation, result);
        return result;
    }

    public static void Register(
        IServiceCollection services,
        Func<GitOperation, Task> afterPlan,
        Action<GitOperation, GitOperationResult>? finished = null)
    {
        var commands = services.Last(item => item.ServiceType == typeof(IGitOperationCommands)).ImplementationFactory!;
        services.Replace(
            ServiceDescriptor.Scoped<IGitOperationCommands>(provider => new CommandsAfterPlan(
                (IGitOperationCommands)commands(provider),
                afterPlan,
                finished)));
    }
}
