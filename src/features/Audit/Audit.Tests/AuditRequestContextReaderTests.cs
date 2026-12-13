// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class AuditRequestContextReaderTests
{
    private static readonly AuditUserActor User = new("user-1", "user@example.test");
    private static readonly AuditCredentialActor Token = new("pole/web-service-deployment-token", "token-1", "ci");

    [Fact]
    public void A_user_request_records_its_address_user_agent_and_session()
    {
        var context = Request(userId: "user-1", sessionId: "session-1");

        Assert.Equal(
            new AuditRequestContextRecord("203.0.113.9", "AuditTest/1.0", "session-1"),
            Reader(context).Read(User));
    }

    [Fact]
    public void A_credential_request_records_no_session_even_when_a_user_is_signed_in()
    {
        var context = Request(userId: "user-1", sessionId: "session-1");

        Assert.Equal(new AuditRequestContextRecord("203.0.113.9", "AuditTest/1.0", null), Reader(context).Read(Token));
    }

    [Fact]
    public void Another_user_s_session_is_not_recorded()
    {
        var context = Request(userId: "user-2", sessionId: "session-2");

        Assert.Null(Reader(context).Read(User)!.SessionId);
    }

    public static TheoryData<AuditActor> ActorsWithoutRequests => new()
    {
        new AuditAutomationActor("pole/gitops-source", "source-1", "run-1", new AuditUserActor("user-1", null)),
        new AuditSystemActor("pole/personal-tenants"),
    };

    [Theory]
    [MemberData(nameof(ActorsWithoutRequests))]
    public void Automation_and_system_records_have_no_request_context(AuditActor actor) =>
        Assert.Null(Reader(Request(userId: "user-1", sessionId: "session-1")).Read(actor));

    [Fact]
    public void Without_a_request_or_with_recording_off_there_is_no_request_context()
    {
        Assert.Null(new AuditRequestContextReader(new HttpContextAccessor(), new AuditSettings()).Read(User));
        Assert.Null(
            Reader(Request(userId: "user-1"), new AuditSettings { RecordRequestContext = false }).Read(User));
    }

    [Fact]
    public void Client_text_is_cleaned_and_shortened()
    {
        var context = Request(
            userAgent: "Agent\u0000/\r\n" + new string('x', 400),
            sessionId: new string('s', 200),
            userId: "user-1");

        var record = Reader(context).Read(User)!;

        Assert.Equal(AuditRequestContextReader.UserAgentMaximumLength, record.UserAgent!.Length);
        Assert.StartsWith("Agent/xxx", record.UserAgent, StringComparison.Ordinal);
        Assert.Equal(AuditRequestContextReader.SessionIdMaximumLength, record.SessionId!.Length);
    }

    [Fact]
    public void An_ipv4_mapped_address_is_recorded_as_ipv4_and_an_empty_request_records_nothing()
    {
        var mapped = Request(address: IPAddress.Parse("203.0.113.9").MapToIPv6(), userAgent: null);
        var empty = Request(userAgent: null, defaultAddress: false);

        Assert.Equal("203.0.113.9", Reader(mapped).Read(Token)!.ClientAddress);
        Assert.Null(Reader(empty).Read(Token));
    }

    private static AuditRequestContextReader Reader(HttpContext context, AuditSettings? settings = null) =>
        new(new HttpContextAccessor { HttpContext = context }, settings ?? new AuditSettings());

    private static DefaultHttpContext Request(
        IPAddress? address = null,
        string? userAgent = "AuditTest/1.0",
        string? userId = null,
        string? sessionId = null,
        bool defaultAddress = true)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = address ?? (defaultAddress ? IPAddress.Parse("203.0.113.9") : null);
        if (userAgent is not null)
            context.Request.Headers.UserAgent = userAgent;
        var claims = new List<Claim>();
        if (userId is not null)
            claims.Add(new Claim(Claims.UserId, userId));
        if (sessionId is not null)
            claims.Add(new Claim(Claims.SessionId, sessionId));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        return context;
    }
}
