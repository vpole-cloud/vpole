// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>Gives every case its own tenant on the shared API host.</summary>
public abstract class SeaweedFSHostTestBase(
    SeaweedFSHostFixture fixture
) : IAsyncLifetime
{
    protected const string Route = SeaweedFSTestCase.Route;
    protected static readonly System.Text.Json.JsonSerializerOptions Json = SeaweedFSTestCase.Json;

    protected SeaweedFSTestCase Case { get; private set; } = null!;
    protected SeaweedFSTestClock Clock => Case.Host.Clock;

    public async Task InitializeAsync() => Case = await (await LoadHostAsync(fixture)).CreateCaseAsync();

    public Task DisposeAsync()
    {
        Case.Dispose();
        return Task.CompletedTask;
    }

    protected virtual Task<SeaweedFSTestHost> LoadHostAsync(SeaweedFSHostFixture hosts) => hosts.ApiAsync();
}
