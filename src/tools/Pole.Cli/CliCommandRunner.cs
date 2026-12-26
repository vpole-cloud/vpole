// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security;
using System.Text.Json;
using Pole.Cli.Api;
using Pole.Cli.Authentication;
using Pole.Cli.Forwarding;

namespace Pole.Cli;

public sealed class CliCommandRunner(
    HttpClient httpClient,
    CliTokenStore tokenStore,
    OidcAuthenticator authenticator,
    CliConsole console
)
{
    public async Task<int> RunAsync(string[] arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.Length == 0)
            return Usage();

        try
        {
            return arguments[0] switch
            {
                "login" => await LoginAsync(arguments[1..], cancellationToken),
                "status" when arguments.Length == 1 => await StatusAsync(cancellationToken),
                "tenant" => await TenantAsync(arguments[1..], cancellationToken),
                "forward" => await ForwardAsync(arguments[1..], cancellationToken),
                "logout" when arguments.Length == 1 => Logout(),
                _ => Usage(),
            };
        }
        catch (CliLoginRequiredException)
        {
            console.Error.WriteLine("Sign-in is required. Run 'pole login' and retry.");
            return 1;
        }
        catch (CliProfileMissingException)
        {
            console.Error.WriteLine("No Pole server is saved. Run 'pole login --server <url>' first.");
            return 1;
        }
        catch (OperationCanceledException)
        {
            console.Error.WriteLine("The operation timed out or was cancelled before it completed.");
            return 1;
        }
        catch (SocketException)
        {
            console.Error.WriteLine(
                "Could not bind or use the selected loopback port. Choose an available port and retry.");
            return 1;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or ArgumentException or FormatException or TimeoutException
                                          or UnauthorizedAccessException or SecurityException or Win32Exception
                                          or JsonException or WebSocketException)
        {
            console.Error.WriteLine("Pole CLI command failed. Check the server and your access, then retry.");
            return 1;
        }
    }

    private async Task<int> LoginAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (!TryReadServerOption(arguments, out var requestedServer))
            return Usage();

        Uri server;
        PoleServerIdentity identity;
        if (requestedServer is not null)
        {
            server = requestedServer;
            identity = await new PoleServerDiscovery(httpClient).DiscoverAsync(server, cancellationToken);
            await tokenStore.SaveProfileAsync(server, identity, cancellationToken);
        }
        else
        {
            var saved = await tokenStore.LoadProfileAsync(cancellationToken);
            if (saved is null)
            {
                console.Error.WriteLine("No Pole server is saved. Run 'pole login --server <url>' first.");
                return 2;
            }

            (server, identity) = saved.Value;
        }

        var provider = CreateTokenProvider(server, identity);
        var accessToken = await provider.GetAccessTokenAsync(cancellationToken);
        var accountKey = CliAccountIdentity.GetAccountKey(accessToken, identity.Issuer, server);
        var api = CreateApi(server, provider, allowInteractiveLogin: false);
        var tenants = await api.GetTenantsAsync(cancellationToken);
        var labels = TenantSelection.Labels(tenants);
        var signedIn = $"Signed in to {CliConsoleText.SafeValue(server.GetLeftPart(UriPartial.Authority))}.";
        var activeTenantId = await tokenStore.GetActiveTenantAsync(accountKey, cancellationToken);
        if (tenants.FirstOrDefault(tenant => tenant.Id == activeTenantId) is { } activeTenant)
        {
            console.Output.WriteLine($"{signedIn} Active tenant: {labels.Of(activeTenant)}.");
            return 0;
        }

        if (tenants.Count == 0)
        {
            console.Output.WriteLine($"{signedIn} No tenant memberships are available.");
            return 0;
        }

        // The sign-in succeeded, so an open choice of the tenant is not a failure of this command.
        var selected = tenants.Count == 1
            ? tenants[0]
            : ChooseTenant(tenants, $"{signedIn} No tenant is selected. Your tenants:");
        if (selected is null)
        {
            if (console.CanPrompt)
                console.Output.WriteLine($"{signedIn} No tenant is selected. Run 'pole tenant select'.");
            return 0;
        }

        await tokenStore.SaveActiveTenantAsync(accountKey, selected.Id, cancellationToken);
        console.Output.WriteLine($"{signedIn} Selected tenant: {labels.Of(selected)}.");
        return 0;
    }

    private async Task<int> StatusAsync(CancellationToken cancellationToken)
    {
        var profile = await LoadProfileAsync(cancellationToken);
        if (profile is null)
        {
            console.Output.WriteLine("No Pole server is saved. Run 'pole login --server <url>' to get started.");
            return 0;
        }

        var (server, identity) = profile.Value;
        var provider = CreateTokenProvider(server, identity);
        try
        {
            var accessToken = await provider.GetAccessTokenAsync(cancellationToken, allowInteractiveLogin: false);
            var accountKey = CliAccountIdentity.GetAccountKey(accessToken, identity.Issuer, server);
            var tenants = await CreateApi(server, provider, allowInteractiveLogin: false)
                .GetTenantsAsync(cancellationToken);
            var activeTenantId = await tokenStore.GetActiveTenantAsync(accountKey, cancellationToken);
            var activeTenant = tenants.FirstOrDefault(tenant => tenant.Id == activeTenantId);
            console.Output.WriteLine($"Server: {CliConsoleText.SafeValue(server.GetLeftPart(UriPartial.Authority))}");
            console.Output.WriteLine("Authentication: signed in");
            console.Output.WriteLine(
                $"Active tenant: {(activeTenant is null ? "not selected" : TenantSelection.Labels(tenants).Of(activeTenant))}");
            return 0;
        }
        catch (CliLoginRequiredException)
        {
            console.Output.WriteLine($"Server: {CliConsoleText.SafeValue(server.GetLeftPart(UriPartial.Authority))}");
            console.Output.WriteLine("Authentication: signed out; run 'pole login'");
            return 0;
        }
    }

    private async Task<int> TenantAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length == 1 && arguments[0] == "list")
        {
            var (_, _, _, accountKey, tenants) = await GetAuthenticatedTenantsAsync(cancellationToken);
            var selected = await tokenStore.GetActiveTenantAsync(accountKey, cancellationToken);
            var labels = TenantSelection.Labels(tenants);
            foreach (var tenant in tenants)
                console.Output.WriteLine(
                    $"{(tenant.Id == selected ? "*" : " ")} {labels.Of(tenant)}\t{CliConsoleText.SafeValue(tenant.Role)}");
            if (tenants.Count == 0)
                console.Output.WriteLine("No tenant memberships are available.");
            return 0;
        }

        return arguments switch
        {
            ["select"] => await SelectTenantAsync(null, false, cancellationToken),
            ["select", "--id", var id] when !string.IsNullOrWhiteSpace(id) => await SelectTenantAsync(
                id,
                true,
                cancellationToken),
            ["select", var name] when !string.IsNullOrWhiteSpace(name) && name != "--id" => await SelectTenantAsync(
                name,
                false,
                cancellationToken),
            _ => Usage(),
        };
    }

    private async Task<int> SelectTenantAsync(
        string? input,
        bool isId,
        CancellationToken cancellationToken)
    {
        var (_, _, _, accountKey, tenants) = await GetAuthenticatedTenantsAsync(cancellationToken);
        if (tenants.Count == 0)
        {
            console.Error.WriteLine("No tenant memberships are available.");
            return 1;
        }

        var result = input switch
        {
            null when tenants.Count == 1 => new TenantSelectionFound(tenants[0]),
            null => new TenantSelectionAmbiguous(tenants),
            _ when isId => TenantSelection.ResolveId(input, tenants),
            _ => TenantSelection.Resolve(input, tenants),
        };
        if (result is TenantSelectionNotFound)
        {
            console.Error.WriteLine(
                $"Tenant '{CliConsoleText.SafeValue(input)}' is not available to this account by exact ID or name.");
            console.Error.WriteLine("Run 'pole tenant list' to see your tenants.");
            return 1;
        }

        var selected = result switch
        {
            TenantSelectionFound found => found.Tenant,
            TenantSelectionAmbiguous when input is null => ChooseTenant(tenants, "Several tenants are available:"),
            TenantSelectionAmbiguous ambiguous => ChooseMatchingTenant(input!, ambiguous.Matches),
            _ => null,
        };
        if (selected is null)
            return 1;

        await tokenStore.SaveActiveTenantAsync(accountKey, selected.Id, cancellationToken);
        console.Output.WriteLine($"Active tenant: {TenantSelection.Labels(tenants).Of(selected)}.");
        return 0;
    }

    private TenantDto? ChooseTenant(IReadOnlyList<TenantDto> tenants, string headerWithoutTerminal)
    {
        var labels = TenantSelection.Labels(tenants);
        return CliChoice.Choose(
            console,
            tenants,
            labels.Of,
            new ChoiceTexts(
                "Select a tenant:",
                "Tenant number: ",
                headerWithoutTerminal,
                TenantSelection.Hint(tenants, labels)));
    }

    /// <summary>What the user typed fits several tenants, by name or by ID, so every row shows its ID.</summary>
    private TenantDto? ChooseMatchingTenant(string input, IReadOnlyList<TenantDto> matches)
    {
        var header = $"More than one tenant matches '{CliConsoleText.SafeValue(input)}':";
        return CliChoice.Choose(
            console,
            matches,
            TenantSelection.Labels(matches).WithId,
            new ChoiceTexts(header, "Tenant number: ", header, "Run 'pole tenant select --id <id>'."));
    }

    private async Task<int> ForwardAsync(string[] arguments, CancellationToken cancellationToken)
    {
        string? kind = null;
        string? name = null;
        var options = arguments;
        if (arguments.Length > 0 && !arguments[0].StartsWith("--", StringComparison.Ordinal))
        {
            var separator = arguments[0].IndexOf('/');
            if (separator <= 0)
                return Usage();
            kind = arguments[0][..separator];
            name = arguments[0][(separator + 1)..];
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(name))
                return Usage();
            options = arguments[1..];
        }

        if (!TryReadForwardOptions(options, out var deploymentId, out var endpoint, out var localPort) ||
            (name is null && (deploymentId is not null || endpoint is not null)))
            return Usage();

        var (server, _, provider, accountKey, tenants) = await GetAuthenticatedTenantsAsync(cancellationToken);
        var savedTenantId = await tokenStore.GetActiveTenantAsync(accountKey, cancellationToken);
        var tenant = FindForwardTenant(tenants, savedTenantId);
        if (tenant is null)
            return 1;

        _ = WebSocketPrivateAccessStreamTransport.GetEndpoint(server);
        var api = CreateApi(server, provider, allowInteractiveLogin: false);
        var tenantLabel = TenantSelection.Labels(tenants).Of(tenant);
        var selected = kind is null || name is null
            ? await FindOwnRouteAsync(api, tenant.Id, tenantLabel, cancellationToken)
            : await FindNamedRouteAsync(
                api,
                tenant.Id,
                tenantLabel,
                new NamedResource(kind, name, deploymentId, endpoint),
                cancellationToken);
        if (selected is null)
            return 1;

        var connectionFactory = new AuthorizedPrivateAccessConnectionFactory(
            server,
            api,
            new WebSocketPrivateAccessStreamTransport());
        var forwarder = new LocalForwarder(
            tenant.Id,
            selected.GrantId,
            connectionFactory,
            new ConnectionFailureReport(console, TimeProvider.System).Write);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Console.CancelKeyPress += CancelForward;
        try
        {
            console.Output.WriteLine($"Tenant: {tenantLabel}");
            console.Output.WriteLine(
                $"Resource: {CliConsoleText.SafeValue(selected.Kind)}/{CliConsoleText.SafeValue(selected.Name)}");
            console.Output.WriteLine($"Endpoint: {CliConsoleText.SafeValue(selected.EndpointName)}");
            await forwarder.RunAsync(
                localPort,
                cancellation.Token,
                async listening =>
                {
                    // Saved only now, so a command that fails or is cancelled earlier leaves the selection as it was.
                    if (tenant.Id != savedTenantId)
                        await tokenStore.SaveActiveTenantAsync(accountKey, tenant.Id, cancellation.Token);
                    console.Output.WriteLine($"Listening: {listening.Address}:{listening.Port}");
                    console.Output.WriteLine("Press Ctrl+C to stop.");
                });
        }
        finally
        {
            Console.CancelKeyPress -= CancelForward;
        }

        return 0;

        void CancelForward(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        }
    }

    private TenantDto? FindForwardTenant(IReadOnlyList<TenantDto> tenants, string? savedTenantId)
    {
        if (tenants.FirstOrDefault(tenant => tenant.Id == savedTenantId) is { } saved)
            return saved;
        if (tenants.Count == 0)
        {
            console.Error.WriteLine("No tenant memberships are available.");
            return null;
        }

        if (savedTenantId is null)
            return tenants.Count == 1
                ? tenants[0]
                : ChooseTenant(tenants, "No tenant is selected. Several tenants are available:");

        // The same resource name can exist in another tenant, so the last tenant that is left is not taken silently.
        console.Error.WriteLine("The selected tenant is no longer available to this account.");
        return ChooseTenant(tenants, "Available tenants:");
    }

    private async Task<ForwardRoute?> FindOwnRouteAsync(
        PrivateAccessApiClient api,
        string tenantId,
        string tenantLabel,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PrivateAccessGrantDto> grants;
        try
        {
            grants = await api.GetGrantsAsync(tenantId, cancellationToken);
        }
        catch (PrivateAccessListUnavailableException)
        {
            console.Error.WriteLine(
                "The server could not list what you can reach. Retry, or run 'pole forward <kind>/<name>'.");
            return null;
        }

        var routes = ForwardRoutes.FromOwnGrants(grants);
        if (routes is null)
        {
            console.Error.WriteLine("This server does not list resources by name. Run 'pole forward <kind>/<name>'.");
            return null;
        }

        if (routes.Count == 0)
            console.Error.WriteLine($"You have no Private Access that can be used now in tenant {tenantLabel}.");
        if (routes.Count <= 1)
            return routes.FirstOrDefault();

        // Several endpoints of one resource need the option as well, so the hint names it when it can be needed.
        var severalEndpoints = routes.DistinctBy(route => (route.Kind, route.Name)).Count() < routes.Count;
        return ChooseRoute(
            routes,
            route => $"{route.Kind}/{route.Name}, endpoint {route.EndpointName}",
            new ChoiceTexts(
                $"Select a resource in tenant {tenantLabel}:",
                "Resource number: ",
                $"Several resources are available in tenant {tenantLabel}:",
                severalEndpoints
                    ? "Run 'pole forward <kind>/<name>', with '--endpoint <endpoint>' when a resource has several."
                    : "Run 'pole forward <kind>/<name>'."));
    }

    private async Task<ForwardRoute?> FindNamedRouteAsync(
        PrivateAccessApiClient api,
        string tenantId,
        string tenantLabel,
        NamedResource resource,
        CancellationToken cancellationToken)
    {
        // The endpoint is matched here by its ID or name; the server knows only the ID.
        var grants = await api.GetResourceGrantsAsync(
            tenantId,
            resource.Kind,
            resource.Name,
            resource.DeploymentId,
            endpointId: null,
            cancellationToken);
        var routes = ForwardRoutes.FromResourceGrants(resource.Kind, resource.Name, resource.Endpoint, grants);
        var label = $"{CliConsoleText.SafeValue(resource.Kind)}/{CliConsoleText.SafeValue(resource.Name)}";
        if (routes.Count == 0)
        {
            console.Error.WriteLine($"No eligible Private Access grant was found for {label} in tenant {tenantLabel}.");
            console.Error.WriteLine("Run 'pole forward' to see what you can reach.");
        }

        if (routes.Count <= 1)
            return routes.FirstOrDefault();
        var header = $"Several endpoints are available for {label} in tenant {tenantLabel}:";
        return ChooseRoute(
            routes,
            route => $"endpoint {route.EndpointName}",
            new ChoiceTexts(
                header,
                "Endpoint number: ",
                header,
                "Run 'pole forward <kind>/<name> --endpoint <endpoint>'."));
    }

    /// <summary>
    ///     Routes that still look the same differ in their deployment or endpoint ID. Both are shown then, and the options
    ///     accept them.
    /// </summary>
    private ForwardRoute? ChooseRoute(
        IReadOnlyList<ForwardRoute> routes,
        Func<ForwardRoute, string> getName,
        ChoiceTexts texts)
    {
        var labels = new NameLabels<ForwardRoute>(
            routes,
            getName,
            route => $"{route.EndpointId}, deployment {route.DeploymentId}");
        const string withId = "'pole forward <kind>/<name> --endpoint <id> --deployment <id>'";
        var needId = routes.Count(labels.NeedsId);
        if (needId == routes.Count)
            texts = texts with { Hint = $"Run {withId}." };
        else if (needId > 0)
            texts = texts with { Hint = $"{texts.Hint.TrimEnd('.')}, or {withId} where an ID is shown." };
        return CliChoice.Choose(console, routes, labels.Of, texts);
    }

    private int Logout()
    {
        tokenStore.Clear();
        console.Output.WriteLine("Signed out of the saved Pole server on this device.");
        return 0;
    }

    private async
        Task<(Uri Server, PoleServerIdentity Identity, OidcAccessTokenProvider Provider, string AccountKey,
            IReadOnlyList<TenantDto> Tenants)> GetAuthenticatedTenantsAsync(CancellationToken cancellationToken)
    {
        var profile = await LoadProfileAsync(cancellationToken) ?? throw new CliProfileMissingException();
        var (server, identity) = profile;
        var provider = CreateTokenProvider(server, identity);
        var accessToken = await provider.GetAccessTokenAsync(cancellationToken, allowInteractiveLogin: false);
        var accountKey = CliAccountIdentity.GetAccountKey(accessToken, identity.Issuer, server);
        var tenants = await CreateApi(server, provider, allowInteractiveLogin: false)
            .GetTenantsAsync(cancellationToken);
        return (server, identity, provider, accountKey, tenants);
    }

    private async Task<(Uri Server, PoleServerIdentity Identity)?> LoadProfileAsync(CancellationToken cancellationToken)
    {
        var saved = await tokenStore.LoadProfileAsync(cancellationToken);
        return saved;
    }

    private OidcAccessTokenProvider CreateTokenProvider(Uri server, PoleServerIdentity identity) => new(
        identity.Issuer,
        identity.ClientId,
        server,
        authenticator,
        tokenStore);

    private PrivateAccessApiClient CreateApi(
        Uri server,
        OidcAccessTokenProvider provider,
        bool allowInteractiveLogin) => new(
        httpClient,
        server,
        cancellationToken => provider.GetAccessTokenAsync(cancellationToken, allowInteractiveLogin));

    private static bool TryReadServerOption(string[] arguments, out Uri? server)
    {
        server = null;
        if (arguments.Length == 0)
            return true;
        if (arguments.Length != 2 || arguments[0] != "--server" ||
            !Uri.TryCreate(arguments[1], UriKind.Absolute, out var parsed))
            return false;
        server = parsed;
        return true;
    }

    private static bool TryReadForwardOptions(
        string[] arguments,
        out string? deploymentId,
        out string? endpointId,
        out int localPort)
    {
        deploymentId = null;
        endpointId = null;
        localPort = 0;
        var localPortSpecified = false;
        for (var index = 0; index < arguments.Length; index++)
        {
            if (index + 1 >= arguments.Length)
                return false;
            var option = arguments[index++];
            var value = arguments[index];
            switch (option)
            {
                case "--deployment" when deploymentId is null && !string.IsNullOrWhiteSpace(value):
                    deploymentId = value;
                    break;
                case "--endpoint" when endpointId is null && !string.IsNullOrWhiteSpace(value):
                    endpointId = value;
                    break;
                case "--local-port" when !localPortSpecified && int.TryParse(value, out var parsedPort) &&
                    parsedPort is >= 0 and <= 65535:
                    localPort = parsedPort;
                    localPortSpecified = true;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private int Usage()
    {
        console.Error.WriteLine(
            "Usage: pole login [--server <url>] | pole status | pole tenant list | pole tenant select [<name> | --id <tenant-id>] | pole forward [<kind>/<name> [--endpoint <name>] [--deployment <id>]] [--local-port <port>] | pole logout");
        return 2;
    }

    private sealed class CliProfileMissingException() : InvalidOperationException("No Pole server is saved.");

    private sealed record NamedResource(
        string Kind,
        string Name,
        string? DeploymentId,
        string? Endpoint
    );
}
