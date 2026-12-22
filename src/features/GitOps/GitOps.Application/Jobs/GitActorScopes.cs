// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.Database;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.GitOps.Application.Jobs;

/// <summary>
///     Opens a dependency-injection scope that acts for one Git operation or removal. The provider of the resource is
///     resolved from this scope, so the commands it sends run as that Git actor.
/// </summary>
public sealed class GitActorScopes(
    IServiceScopeFactory scopes
)
{
    public AsyncServiceScope Create(GitOperationActor actor) => CreateFor(actor);

    /// <summary>The removal's commands join the executor's transaction and never commit it.</summary>
    public AsyncServiceScope Create(GitRemovalActor actor, JoinableMongoTransaction transaction)
    {
        var scope = CreateFor(actor);
        scope.ServiceProvider.GetRequiredService<CommandTransactions>().Join(transaction);
        return scope;
    }

    private AsyncServiceScope CreateFor(AutomationActor actor)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActorContext>().Establish(actor);
        return scope;
    }
}
