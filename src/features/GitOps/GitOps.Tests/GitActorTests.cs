// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Xunit;

namespace Pole.Features.GitOps.Tests;

public sealed class GitActorTests
{
    private static readonly ResourceAddress Address = new("RedisService", "cache");

    private static readonly GitOperationActor Operation = new(
        new GitOperation(
            new GitOperationInput(
                new GitMutationContext(
                    "tenant",
                    "source",
                    "run",
                    1,
                    "url",
                    new GitExecutionAuthority(1, 1, "worker", 1, "commit")),
                new CompiledDeclaration(Address, JsonSerializer.SerializeToElement(new { }), "hash", [], "file", 1),
                DeclarationPhase.Prepare,
                "redis-1"),
            null!));

    private static readonly GitRemovalActor Removal = new(
        new GitLifecycleAuthority("tenant", "source", "run", 1, 1, 1, "worker", 1, "preview", "action"),
        new GitLifecycleResourceReference(Address, "redis-1"));

    [Fact]
    public void Each_actor_covers_only_its_own_effect_on_its_own_resource()
    {
        AssertCoversOnly(Operation, ResourceCommandEffect.Apply, ResourceCommandEffect.Remove);
        AssertCoversOnly(Removal, ResourceCommandEffect.Remove, ResourceCommandEffect.Apply);
    }

    private static void AssertCoversOnly(
        AutomationActor actor,
        ResourceCommandEffect allowed,
        ResourceCommandEffect other)
    {
        var target = new ResourceCommandTarget("tenant", "RedisService", "cache", allowed);

        Assert.True(actor.Covers(target));
        Assert.False(actor.Covers(target with { TenantId = "other" }));
        Assert.False(actor.Covers(target with { Kind = "Secret" }));
        Assert.False(actor.Covers(target with { Name = "cache-2" }));
        Assert.False(actor.Covers(target with { Name = "CACHE" }));
        Assert.False(actor.Covers(target with { Effect = other }));
    }
}
