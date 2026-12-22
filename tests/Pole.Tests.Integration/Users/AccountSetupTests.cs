// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Pole.Features.Events.Abstractions;
using Pole.Features.Users.Application.AccountSetup;
using Pole.Features.Users.Application.Consumers;
using Pole.Features.Users.Application.Identity;
using Pole.Features.Users.Events;
using Xunit;

namespace Pole.Tests.Integration.Users;

public sealed class AccountSetupTests
{
    [Theory]
    [InlineData(false, false, "VERIFY_EMAIL,UPDATE_PASSWORD")]
    [InlineData(false, true, "VERIFY_EMAIL,UPDATE_PASSWORD")]
    [InlineData(true, false, "VERIFY_EMAIL")]
    [InlineData(true, true, null)]
    public async Task Setup_email_asks_only_for_what_the_account_misses(
        bool hasPassword,
        bool verified,
        string? expectedActions)
    {
        using var keycloak = new Keycloak { HasPassword = hasPassword, EmailVerified = verified };

        await keycloak.CreateConsumer().Handle(new AccountSetupRequestedEvent("subject", EventCore.Create()));

        if (expectedActions is null)
        {
            Assert.Empty(keycloak.Emails);
            return;
        }

        var email = Assert.Single(keycloak.Emails);
        Assert.Equal(expectedActions.Split(','), email.Actions);
        var query = QueryHelpers.ParseQuery(email.Uri.Query);
        Assert.Equal("https://console.test/", query["redirect_uri"].Single());
        Assert.Equal("pole.control-plane.ui", query["client_id"].Single());
    }

    [Fact]
    public async Task Failed_email_is_reported_to_the_bus_and_a_redelivery_sends_it_without_creating_a_user()
    {
        using var keycloak = new Keycloak { EmailStatus = HttpStatusCode.InternalServerError };
        var consumer = keycloak.CreateConsumer();
        var message = new AccountSetupRequestedEvent("subject", EventCore.Create());

        await Assert.ThrowsAsync<HttpRequestException>(() => consumer.Handle(message));
        keycloak.EmailStatus = HttpStatusCode.NoContent;
        await consumer.Handle(message);

        Assert.Equal(2, keycloak.Emails.Count);
        Assert.DoesNotContain(keycloak.Calls, call => call.StartsWith("POST ") && call.EndsWith("/users"));
    }

    [Fact]
    public async Task Account_deleted_before_delivery_needs_no_email()
    {
        using var keycloak = new Keycloak { Exists = false };

        await keycloak.CreateConsumer().Handle(new AccountSetupRequestedEvent("subject", EventCore.Create()));

        Assert.Empty(keycloak.Emails);
    }

    private sealed class Keycloak : HttpMessageHandler
    {
        public bool Exists { get; init; } = true;
        public bool HasPassword { get; init; }
        public bool EmailVerified { get; init; }
        public HttpStatusCode EmailStatus { get; set; } = HttpStatusCode.NoContent;
        public List<(Uri Uri, string[] Actions)> Emails { get; } = [];
        public List<string> Calls { get; } = [];

        public SendAccountSetupConsumer CreateConsumer() => new(
            new KeycloakIdentityProvider(
                new HttpClient(this, disposeHandler: false),
                Options.Create(
                    new KeycloakOptions
                    {
                        BaseUrl = "https://identity.test", Realm = "pole", AdminClientId = "admin",
                        AdminClientSecret = "test",
                    })),
            new AccountSetupLinks(
                Options.Create(new AccountSetupOptions { FrontendUrl = "https://console.test" })));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(request.Method + " " + path);
            if (path.EndsWith("/token"))
                return Json(new { access_token = "service-token" });
            if (path.EndsWith("/users/subject/credentials"))
                return Json(HasPassword ? new[] { new { type = "password" } } : []);
            if (path.EndsWith("/users/subject"))
                return Exists
                    ? Json(new { id = "subject", emailVerified = EmailVerified })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/users/subject/execute-actions-email"))
            {
                var actions = await request.Content!.ReadFromJsonAsync<string[]>(cancellationToken);
                Emails.Add((request.RequestUri, actions!));
                return new HttpResponseMessage(EmailStatus);
            }

            throw new InvalidOperationException("Unexpected identity request: " + request.Method + " " + path);
        }

        private static HttpResponseMessage Json<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
