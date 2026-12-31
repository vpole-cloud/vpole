// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

public sealed partial class PoleE2EFixture
{
    private readonly Lock _browserTransportLock = new();
    private SharedContainerStart? _browser;

    public async Task<string> GetBrowserEndpointAsync(CancellationToken cancellationToken) =>
        PlaywrightBrowserContainer.WebSocketEndpoint(await Browser().GetAsync(cancellationToken));

    private SharedContainerStart Browser()
    {
        lock (_browserTransportLock)
        {
            if (_browser is not null)
                return _browser;

            var browser = new SharedContainerStart(
                "browser container start",
                () => PlaywrightBrowserContainer.Build(Identity),
                new SharedContainerStartOptions
                {
                    MeasureRound = () => _timings.Measure("fixture.e2e.browser.transport.start"),
                });
            // Register before startup so a partial failure still disposes the owned container.
            _cleanup.Add(("fixture.e2e.cleanup.browser.container", _ => browser.DisposeAsync().AsTask()));
            return _browser = browser;
        }
    }
}
