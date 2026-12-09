// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Pole.ASP.Helpers;
using Pole.Tests.Integration.Http;
using Xunit;

namespace Pole.Tests.Integration.Api;

public sealed class CurrentUserBindingTests
{
    [Fact]
    public async Task Positional_request_member_binds_user_id_and_email()
    {
        await using var app = await StartApp([new Claim(Claims.UserId, "user-1"), new Claim(Claims.Email, "a@b.test")]);

        var response = await app.GetTestClient().GetAsync("/user");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new CurrentUser("user-1", "a@b.test"), await response.Content.ReadFromJsonAsync<CurrentUser>());
    }

    [Fact]
    public async Task Missing_email_binds_as_null()
    {
        await using var app = await StartApp([new Claim(Claims.UserId, "user-1"), new Claim(Claims.Email, " ")]);

        var response = await app.GetTestClient().GetAsync("/user");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new CurrentUser("user-1", null), await response.Content.ReadFromJsonAsync<CurrentUser>());
    }

    [Fact]
    public async Task Missing_user_id_returns_unauthorized()
    {
        await using var app = await StartApp([new Claim(Claims.Email, "a@b.test")]);

        var response = await app.GetTestClient().GetAsync("/user");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<WebApplication> StartApp(Claim[] claims)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (BadHttpRequestException ex)
            {
                context.Response.StatusCode = ex.StatusCode;
            }
        });
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            return next(context);
        });
        app.MapGet("/user", ([AsParameters] UserRequest request) => Results.Ok(request.User));
        await app.StartAsync();
        return app;
    }

    private sealed record UserRequest(
        CurrentUser User
    );
}
