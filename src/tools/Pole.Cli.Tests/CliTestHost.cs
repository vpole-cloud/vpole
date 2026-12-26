// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using Pole.Cli.Api;
using Pole.Cli.Authentication;

namespace Pole.Cli.Tests;

/// <summary>Runs commands against a signed-in profile, a fake server and an in-memory console.</summary>
internal sealed class CliTestHost : IDisposable
{
    public static readonly Uri Server = new("https://pole.example/");
    private static readonly PoleServerIdentity Identity = new(
        new Uri("https://identity.example/realms/pole"),
        "pole.cli");

    private readonly string directory = Path.Combine(Path.GetTempPath(), "pole-cli-test-" + Guid.NewGuid().ToString("N"));
    private readonly CliTokenStore tokenStore;
    private readonly HttpClient http;
    private readonly string accountKey = CliAccountIdentity.GetAccountKey(Jwt("account-one"), Identity.Issuer, Server);

    public CliTestHost()
    {
        tokenStore = new CliTokenStore(Path.Combine(directory, "cli", "tokens.json"));
        http = new HttpClient(new StubHandler(Respond));
    }

    public TenantDto[] Tenants { get; set; } = [new("tenant-1", "Acme", "Owner", true)];

    /// <summary>The body of the list of own grants; anonymous objects show exactly what a server sends.</summary>
    public object[] OwnGrants { get; set; } = [];

    public object[] ResourceGrants { get; set; } = [];

    public HttpStatusCode OwnGrantsStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>The answer to a new session, or null for a request that times out.</summary>
    public HttpStatusCode? SessionStatus { get; set; } = HttpStatusCode.Conflict;

    public List<string> Requests { get; } = [];

    public ConsoleText Output { get; } = new();

    public ConsoleText Error { get; } = new();

    public async Task SignInAsync(string? activeTenantId = null)
    {
        await tokenStore.SaveProfileAsync(Server, Identity, CancellationToken.None);
        await tokenStore.SaveAsync(
            Identity.Issuer,
            Identity.ClientId,
            Server,
            new OidcTokens(Jwt("account-one"), null, DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);
        if (activeTenantId is not null)
            await tokenStore.SaveActiveTenantAsync(accountKey, activeTenantId, CancellationToken.None);
    }

    public Task<string?> ActiveTenantAsync() => tokenStore.GetActiveTenantAsync(accountKey, CancellationToken.None);

    /// <summary>Runs in a terminal when there is <paramref name="typed" /> input, and without one otherwise.</summary>
    public Task<int> RunAsync(string? typed, string[] arguments, CancellationToken cancellationToken = default) =>
        new CliCommandRunner(
                http,
                tokenStore,
                new OidcAuthenticator(http, new NoBrowser()),
                new CliConsole(
                    typed is null ? new UnreadableInput() : new StringReader(typed),
                    Output,
                    Error,
                    CanPrompt: typed is not null))
            .RunAsync(arguments, cancellationToken);

    public static string Lines(params string[] lines) =>
        string.Concat(lines.Select(line => line + Environment.NewLine));

    public void Dispose()
    {
        http.Dispose();
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Requests)
            Requests.Add(request.RequestUri.PathAndQuery);
        if (path == "/api/v1/tenants")
            return Json(Tenants);
        if (path == "/api/v1/private-access/grants")
            return OwnGrantsStatus == HttpStatusCode.OK ? Json(OwnGrants) : new HttpResponseMessage(OwnGrantsStatus);
        if (path.StartsWith("/api/v1/private-access/resources/", StringComparison.Ordinal))
            return Json(new { items = ResourceGrants });
        if (!path.EndsWith("/sessions", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        return new HttpResponseMessage(
            SessionStatus ?? throw new TaskCanceledException("The request timed out.", new TimeoutException()));
    }

    private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static string Jwt(string subject)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"sub\":\"{subject}\"}}"))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"header.{payload}.signature";
    }

    /// <summary>What the command printed. A test may read it while the command still writes.</summary>
    internal sealed class ConsoleText : TextWriter
    {
        private readonly StringBuilder text = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (text)
                text.Append(value);
        }

        public override string ToString()
        {
            lock (text)
                return text.ToString();
        }
    }

    private sealed class NoBrowser : IOidcBrowser
    {
        public void Open(Uri uri) => throw new InvalidOperationException("No command here may open a browser.");
    }

    private sealed class UnreadableInput : TextReader
    {
        public override string ReadLine() =>
            throw new InvalidOperationException("Without a terminal nothing may wait for input.");
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
