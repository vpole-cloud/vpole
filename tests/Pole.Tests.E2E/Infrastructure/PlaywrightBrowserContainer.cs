// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

internal static class PlaywrightBrowserContainer
{
    private const int PlaywrightPort = 3000;

    // The browser server must run the exact Playwright version of the client package, or it rejects the
    // WebSocket handshake with 428 Precondition Required. Deriving it keeps package updates in sync.
    private static readonly string PlaywrightVersion = ResolveClientVersion();

    public static IContainer Build(TestRunIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new ContainerBuilder($"mcr.microsoft.com/playwright:v{PlaywrightVersion}-noble")
            .WithTestOwnership(identity)
            .WithImagePullPolicy(PullPolicy.Missing)
            .WithEntrypoint("/bin/sh", "-c")
            .WithCommand($"npx -y playwright@{PlaywrightVersion} run-server --port {PlaywrightPort} --host 0.0.0.0")
            .WithPortBinding(PlaywrightPort, assignRandomHostPort: true)
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.IpcMode = "host")
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPort(PlaywrightPort).ForPath("/json")))
            .Build();
    }

    public static string WebSocketEndpoint(IContainer container) =>
        $"ws://{container.Hostname}:{container.GetMappedPublicPort(PlaywrightPort)}/";

    private static string ResolveClientVersion()
    {
        // The package's informational version is a constant 1.0.0; its file version carries the release.
        var version = typeof(Microsoft.Playwright.IPlaywright).Assembly
            .GetCustomAttribute<AssemblyFileVersionAttribute>()
            ?.Version;
        return Version.TryParse(version, out var parsed) && parsed.Build >= 0
            ? parsed.ToString(3)
            : throw new InvalidOperationException(
                $"Microsoft.Playwright declares an unusable file version '{version}'.");
    }
}
