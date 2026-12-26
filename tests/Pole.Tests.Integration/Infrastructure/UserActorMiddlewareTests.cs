// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Pole.Actors;
using Pole.ASP.Helpers;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class UserActorMiddlewareTests
{
    [Theory]
    [InlineData("pole-platform-admin", true)]
    [InlineData("some-other-role", false)]
    public async Task ASignedInUserBecomesTheActorOfTheRequest(string role, bool administrator)
    {
        var actors = await InvokeAsync(
            new ClaimsIdentity(
                [
                    new Claim(Claims.UserId, "user-1"), new Claim(Claims.Email, "a@b.test"),
                    new Claim(Claims.Roles, role)
                ],
                "test"));

        Assert.Equal(new UserActor("user-1", "a@b.test", administrator), actors.Current);
    }

    [Fact]
    public async Task ACallerWithoutAnIdentifiedUserIsAnonymous()
    {
        Assert.IsType<AnonymousActor>((await InvokeAsync(new ClaimsIdentity())).Current);
        Assert.IsType<AnonymousActor>(
            (await InvokeAsync(new ClaimsIdentity([new Claim(Claims.UserId, "user-1")]))).Current);
        Assert.IsType<AnonymousActor>(
            (await InvokeAsync(new ClaimsIdentity([new Claim(Claims.Roles, Roles.Admin)], "test"))).Current);
        Assert.IsType<AnonymousActor>(
            (await InvokeAsync(new ClaimsIdentity([new Claim(Claims.UserId, " ")], "test"))).Current);
    }

    [Fact]
    public void ReadingAnActorThatNobodyEstablishedFails() =>
        Assert.Throws<InvalidOperationException>(() => new ActorContext().Current);

    [Fact]
    public void AScopeNeverChangesItsActor()
    {
        var actors = new ActorContext();
        var first = new UserActor("user-1", null, false);
        actors.Establish(first);
        actors.Establish(first with { });

        Assert.Throws<InvalidOperationException>(() => actors.Establish(first with { UserId = "user-2" }));
        Assert.Equal(first, actors.Current);
    }

    private static async Task<ActorContext> InvokeAsync(ClaimsIdentity identity)
    {
        var actors = new ActorContext();
        var called = false;
        var middleware = new UserActorMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(new DefaultHttpContext { User = new ClaimsPrincipal(identity) }, actors);
        Assert.True(called);
        return actors;
    }
}
