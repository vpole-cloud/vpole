// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Pole.Cli.Api;
using Pole.Cli.Authentication;
using Pole.Cli.Forwarding;
using Xunit;
using static Pole.Cli.Tests.CliTestHost;

namespace Pole.Cli.Tests;

public sealed class CliForwardCommandTests : IDisposable
{
    private static readonly TenantDto Acme = new("tenant-1", "Acme", "Owner", true);
    private static readonly TenantDto Beta = new("tenant-2", "Beta", "Viewer", false);

    private readonly CliTestHost cli = new();

    public void Dispose() => cli.Dispose();

    [Fact]
    public async Task The_only_tenant_and_the_only_grant_connect_without_any_argument()
    {
        cli.OwnGrants = [OwnGrant("grant-1", "redis", "cache", "Redis")];
        await cli.SignInAsync();

        await ForwardAsync(null, ["forward"]);

        Assert.StartsWith(
            Lines("Tenant: Acme", "Resource: redis/cache", "Endpoint: Redis") + "Listening: 127.0.0.1:",
            cli.Output.ToString());
        Assert.Empty(cli.Error.ToString());
        Assert.Equal("tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Several_resources_are_offered_in_a_terminal()
    {
        cli.OwnGrants = TwoResources();
        await cli.SignInAsync("tenant-1");

        await ForwardAsync("2\n", ["forward", "--local-port", "0"]);

        Assert.Equal(
            Lines(
                "Select a resource in tenant Acme:",
                "1. postgres/orders, endpoint PostgreSQL read/write",
                "2. redis/cache, endpoint Redis") + "Resource number: ",
            cli.Error.ToString());
        Assert.StartsWith(Lines("Tenant: Acme", "Resource: redis/cache"), cli.Output.ToString());
    }

    [Fact]
    public async Task Several_resources_without_a_terminal_are_listed_and_the_command_fails()
    {
        cli.OwnGrants = TwoResources();
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));

        Assert.Equal(
            Lines(
                "Several resources are available in tenant Acme:",
                "- postgres/orders, endpoint PostgreSQL read/write",
                "- redis/cache, endpoint Redis",
                "Run 'pole forward <kind>/<name>'."),
            cli.Error.ToString());
        Assert.Empty(cli.Output.ToString());
        // The command failed, so not even the only tenant is saved.
        Assert.Null(await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task The_hint_names_the_endpoint_option_when_one_resource_has_several()
    {
        cli.OwnGrants =
        [
            OwnGrant("grant-1", "webservice", "shop", "http"),
            OwnGrant("grant-2", "webservice", "shop", "metrics") with { EndpointId = "metrics" },
        ];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));

        Assert.EndsWith(
            Lines(
                "- webservice/shop, endpoint http",
                "- webservice/shop, endpoint metrics",
                "Run 'pole forward <kind>/<name>', with '--endpoint <endpoint>' when a resource has several."),
            cli.Error.ToString());
    }

    [Theory]
    [InlineData("postgres", "orders")]
    [InlineData("redis", "cache")]
    [InlineData("seaweedfs", "files")]
    [InlineData("webservice", "shop")]
    public async Task A_printed_choice_works_when_it_is_typed_as_the_resource(string kind, string name)
    {
        cli.OwnGrants =
        [
            OwnGrant("grant-1", kind, name, "Main"),
            OwnGrant("grant-2", "redis", "another", "Redis"),
        ];
        cli.ResourceGrants =
        [
            new PrivateAccessResourceGrantDto(
                "grant-1",
                "deployment-1",
                kind,
                DateTimeOffset.UtcNow.AddHours(1),
                "Main"),
        ];
        await cli.SignInAsync("tenant-1");
        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));
        var row = Assert.Single(
            cli.Error.ToString().Split(Environment.NewLine),
            line => line.EndsWith(", endpoint Main", StringComparison.Ordinal));
        var typed = row["- ".Length..row.IndexOf(',')];

        await ForwardAsync(null, ["forward", typed]);

        Assert.Contains($"/api/v1/private-access/resources/{kind}/grants?name={name}", cli.Requests);
        Assert.StartsWith(Lines("Tenant: Acme", $"Resource: {kind}/{name}", "Endpoint: Main"), cli.Output.ToString());
    }

    [Fact]
    public async Task Grants_that_cannot_be_used_are_not_offered()
    {
        cli.OwnGrants =
        [
            OwnGrant("grant-1", "redis", null, null, available: false),
            OwnGrant("grant-2", "redis", "cache", null, available: false),
        ];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));

        Assert.Equal(Lines("You have no Private Access that can be used now in tenant Acme."), cli.Error.ToString());
    }

    [Fact]
    public async Task Two_grants_for_one_route_use_the_one_that_expires_last()
    {
        cli.OwnGrants =
        [
            OwnGrant("grant-short", "redis", "cache", "Redis", hours: 1),
            OwnGrant("grant-long", "redis", "cache", "Redis", hours: 5),
        ];
        await cli.SignInAsync("tenant-1");

        await ForwardAsync(null, ["forward"], connect: true);

        Assert.Contains("/api/v1/private-access/grants/grant-long/sessions", cli.Requests);
        Assert.DoesNotContain("/api/v1/private-access/grants/grant-short/sessions", cli.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task A_route_that_is_refused_when_it_opens_says_so(HttpStatusCode status)
    {
        cli.OwnGrants = [OwnGrant("grant-1", "redis", "cache", "Redis")];
        cli.SessionStatus = status;
        await cli.SignInAsync("tenant-1");

        await ForwardAsync(null, ["forward"], connect: true);

        Assert.Equal(
            Lines(
                "The connection was refused: the resource or your access to it is not available now. Run 'pole forward' to see what you can reach."),
            cli.Error.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(null)]
    public async Task A_server_that_fails_or_does_not_answer_is_not_called_a_refusal(HttpStatusCode? status)
    {
        cli.OwnGrants = [OwnGrant("grant-1", "redis", "cache", "Redis")];
        cli.SessionStatus = status;
        await cli.SignInAsync("tenant-1");

        await ForwardAsync(null, ["forward"], connect: true);

        Assert.Equal(
            Lines("The connection could not be opened. Check the server and the network, then retry."),
            cli.Error.ToString());
    }

    [Fact]
    public void The_same_failure_is_reported_again_only_after_a_while()
    {
        var time = new ManualTime();
        var report = new ConnectionFailureReport(
            new CliConsole(TextReader.Null, cli.Output, cli.Error, CanPrompt: false),
            time);
        const string refused
            = "The connection was refused: the resource or your access to it is not available now. Run 'pole forward' to see what you can reach.";
        const string signIn = "The connection was closed: sign-in is required. Run 'pole login' and retry.";

        report.Write(new PrivateAccessRefusedException());
        time.Now += TimeSpan.FromSeconds(29);
        report.Write(new PrivateAccessRefusedException());
        Assert.Equal(Lines(refused), cli.Error.ToString());

        time.Now += TimeSpan.FromSeconds(1);
        report.Write(new PrivateAccessRefusedException());
        report.Write(new CliLoginRequiredException());
        Assert.Equal(Lines(refused, refused, signIn), cli.Error.ToString());
    }

    [Fact]
    public async Task Routes_that_look_the_same_show_the_ids_that_the_options_accept()
    {
        cli.OwnGrants =
        [
            OwnGrant("grant-1", "redis", "cache", "Redis"),
            OwnGrant("grant-2", "redis", "cache", "Redis", deployment: "deployment-2"),
        ];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));

        Assert.Equal(
            Lines(
                "Several resources are available in tenant Acme:",
                "- redis/cache, endpoint Redis (ID redis, deployment deployment-1)",
                "- redis/cache, endpoint Redis (ID redis, deployment deployment-2)",
                "Run 'pole forward <kind>/<name> --endpoint <id> --deployment <id>'."),
            cli.Error.ToString());
    }

    [Fact]
    public async Task The_hint_covers_rows_with_and_without_an_id()
    {
        cli.ResourceGrants =
        [
            .. TwoEndpoints(),
            new PrivateAccessResourceGrantDto(
                "grant-3",
                "deployment-2",
                "metrics",
                DateTimeOffset.UtcNow.AddHours(1),
                "Metrics"),
        ];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward", "webservice/shop"]));

        Assert.EndsWith(
            Lines(
                "- endpoint HTTP",
                "- endpoint Metrics (ID metrics, deployment deployment-1)",
                "- endpoint Metrics (ID metrics, deployment deployment-2)",
                "Run 'pole forward <kind>/<name> --endpoint <endpoint>', or 'pole forward <kind>/<name> --endpoint <id> --deployment <id>' where an ID is shown."),
            cli.Error.ToString());
    }

    [Fact]
    public async Task An_older_server_asks_for_the_resource_and_nothing_is_guessed()
    {
        cli.OwnGrants =
        [
            new
            {
                id = "grant-1",
                tenantId = "tenant-1",
                subjectUserId = "user",
                resourceType = "pole/redis",
                resourceId = "resource-1",
                resourceDeploymentId = "deployment-1",
                endpointId = "redis",
                createdAtUtc = DateTimeOffset.UtcNow,
                expiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
                revoked = false,
            },
        ];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync("1\n", ["forward"]));
        Assert.Equal(
            Lines("This server does not list resources by name. Run 'pole forward <kind>/<name>'."),
            cli.Error.ToString());

        // By name it works, and the endpoint shows its ID.
        cli.ResourceGrants =
        [
            new
            {
                grantId = "grant-1", resourceDeploymentId = "deployment-1", endpointId = "redis",
                expiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            }
        ];
        await ForwardAsync(null, ["forward", "redis/cache"]);
        Assert.StartsWith(Lines("Tenant: Acme", "Resource: redis/cache", "Endpoint: redis"), cli.Output.ToString());
    }

    [Fact]
    public async Task A_list_that_the_server_cannot_read_has_its_own_message()
    {
        cli.OwnGrantsStatus = HttpStatusCode.InternalServerError;
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward"]));

        Assert.Equal(
            Lines("The server could not list what you can reach. Retry, or run 'pole forward <kind>/<name>'."),
            cli.Error.ToString());
    }

    [Fact]
    public async Task A_resource_without_a_grant_is_named_with_its_tenant()
    {
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward", "redis/orders/2026"]));

        Assert.Equal(
            Lines(
                "No eligible Private Access grant was found for redis/orders/2026 in tenant Acme.",
                "Run 'pole forward' to see what you can reach."),
            cli.Error.ToString());
        Assert.Contains("/api/v1/private-access/resources/redis/grants?name=orders%2F2026", cli.Requests);
    }

    [Fact]
    public async Task Several_endpoints_of_a_named_resource_are_listed_without_a_terminal()
    {
        cli.ResourceGrants = TwoEndpoints();
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward", "webservice/shop"]));

        Assert.Equal(
            Lines(
                "Several endpoints are available for webservice/shop in tenant Acme:",
                "- endpoint HTTP",
                "- endpoint Metrics",
                "Run 'pole forward <kind>/<name> --endpoint <endpoint>'."),
            cli.Error.ToString());
    }

    [Theory]
    [InlineData("2\n")]
    [InlineData(null, "--endpoint", "Metrics")]
    [InlineData(null, "--endpoint", "metrics")]
    [InlineData(null, "--deployment", "deployment-1", "--endpoint", "metrics")]
    public async Task An_endpoint_is_chosen_by_number_name_or_id(string? typed, params string[] options)
    {
        cli.ResourceGrants = TwoEndpoints();
        await cli.SignInAsync("tenant-1");

        await ForwardAsync(typed, ["forward", "webservice/shop", .. options]);

        Assert.StartsWith(
            Lines("Tenant: Acme", "Resource: webservice/shop", "Endpoint: Metrics"),
            cli.Output.ToString());
        if (typed is not null)
            Assert.Equal(
                Lines(
                    "Several endpoints are available for webservice/shop in tenant Acme:",
                    "1. endpoint HTTP",
                    "2. endpoint Metrics") + "Endpoint number: ",
                cli.Error.ToString());
    }

    [Fact]
    public async Task Without_a_selected_tenant_the_command_asks_and_saves_the_answer_once_it_listens()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        // Nothing to open in the chosen tenant: the command fails and the answer is not kept.
        Assert.Equal(1, await cli.RunAsync("2\n", ["forward"]));
        Assert.Null(await cli.ActiveTenantAsync());

        cli.OwnGrants = [OwnGrant("grant-1", "redis", "cache", "Redis")];
        await ForwardAsync("2\n", ["forward"]);
        Assert.StartsWith(Lines("Tenant: Beta"), cli.Output.ToString());
        Assert.Equal("tenant-2", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Without_a_selected_tenant_and_without_a_terminal_the_tenants_are_listed()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["forward", "redis/cache"]));

        Assert.Equal(
            Lines(
                "No tenant is selected. Several tenants are available:",
                "- Acme",
                "- Beta",
                "Run 'pole tenant select <name>'."),
            cli.Error.ToString());
        Assert.DoesNotContain(cli.Requests, request => request.Contains("private-access", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_lost_tenant_is_never_replaced_silently()
    {
        cli.Tenants = [Beta];
        cli.ResourceGrants = TwoEndpoints();
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["forward", "redis/cache"]));

        Assert.Equal(
            Lines(
                "The selected tenant is no longer available to this account.",
                "Available tenants:",
                "- Beta",
                "Run 'pole tenant select <name>'."),
            cli.Error.ToString());
        Assert.DoesNotContain(cli.Requests, request => request.Contains("private-access", StringComparison.Ordinal));
        Assert.Equal("tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task A_port_in_use_fails_and_does_not_save_the_tenant()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        cli.OwnGrants = [OwnGrant("grant-1", "redis", "cache", "Redis")];
        await cli.SignInAsync();

        var port = ((IPEndPoint)occupied.LocalEndpoint).Port.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await cli.RunAsync(null, ["forward", "--local-port", port]));

        Assert.Contains("Could not bind", cli.Error.ToString());
        Assert.Null(await cli.ActiveTenantAsync());
    }

    /// <summary>Runs until the command listens, optionally opens one local connection, and then stops it.</summary>
    private async Task ForwardAsync(
        string? typed,
        string[] arguments,
        bool connect = false)
    {
        using var stop = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = cli.RunAsync(typed, arguments, stop.Token);
        while (!cli.Output.ToString().Contains("Press Ctrl+C to stop.", StringComparison.Ordinal))
        {
            Assert.False(run.IsCompleted, cli.Error.ToString());
            await Task.Delay(10, limit.Token);
        }

        if (connect)
        {
            var listening = cli.Output
                .ToString()
                .Split(Environment.NewLine)
                .Single(line => line.StartsWith("Listening: "));
            using var client = new TcpClient();
            await client.ConnectAsync(IPEndPoint.Parse(listening["Listening: ".Length..]), limit.Token);
            // The refused session closes the local connection.
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], limit.Token));
        }

        await stop.CancelAsync();
        Assert.Equal(0, await run);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static object[] TwoResources() =>
    [
        OwnGrant("grant-1", "redis", "cache", "Redis"),
        OwnGrant("grant-2", "postgres", "orders", "PostgreSQL read/write"),
    ];

    private static object[] TwoEndpoints() =>
    [
        new PrivateAccessResourceGrantDto("grant-1", "deployment-1", "http", DateTimeOffset.UtcNow.AddHours(1), "HTTP"),
        new PrivateAccessResourceGrantDto(
            "grant-2",
            "deployment-1",
            "metrics",
            DateTimeOffset.UtcNow.AddHours(1),
            "Metrics"),
    ];

    private static PrivateAccessGrantDto OwnGrant(
        string id,
        string kind,
        string? name,
        string? endpoint,
        bool available = true,
        string deployment = "deployment-1",
        int hours = 1) => new(
        id,
        "tenant-1",
        "user",
        $"pole/{kind}",
        $"resource-{name}",
        deployment,
        kind,
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow.AddHours(hours),
        Revoked: false,
        kind,
        name,
        endpoint,
        available);
}
