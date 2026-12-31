// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Core.Internal;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <summary>The real coordinator grains in one silo that keeps their state in memory.</summary>
public sealed class FunctionCoordinatorSilo : IAsyncLifetime
{
    private readonly TimeProvider clock;
    private readonly FunctionCoordinationOptions options;
    private readonly ReservedSiloPorts ports = new();
    private IHost? host;

    // Without the grace period a coordinator may stop a revision right after it was loaded.
    public FunctionCoordinatorSilo() : this(TimeProvider.System, recoveryGraceSeconds: 0)
    {
    }

    /// <param name="clock">The time that the coordinators see. Orleans itself keeps the real one.</param>
    /// <param name="recoveryGraceSeconds">How long a loaded coordinator stops nothing.</param>
    internal FunctionCoordinatorSilo(TimeProvider clock, int recoveryGraceSeconds)
    {
        this.clock = clock;
        options = new FunctionCoordinationOptions { RecoveryGraceSeconds = recoveryGraceSeconds };
    }

    public FunctionCoordinationClient Client => new(Grains, options, TimeProvider.System);

    private IGrainFactory Grains => host!.Services.GetRequiredService<IGrainFactory>();

    public async Task InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(clock);
        builder.Services.AddKeyedSingleton<TimeProvider>(KeyedService.AnyKey, TimeProvider.System);
        builder.UseOrleans(silo => silo
            .UseLocalhostClustering(ports.Next(), ports.Next())
            .AddMemoryGrainStorage(FunctionCoordinationStorage.ProviderName));
        ports.UseIn(builder.Services);
        builder.Services.AddSingleton(new FunctionGatewayOptions());
        builder.Services.AddSingleton(options);
        host = builder.Build();
        await host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (host is not null)
        {
            await host.StopAsync();
            host.Dispose();
        }

        ports.Dispose();
    }

    /// <summary>Unloads the coordinator, so that only its stored state remains.</summary>
    internal async Task ReloadAsync(FunctionRevisionCoordinationKey key)
    {
        var before = await IncarnationAsync();
        await Grains.GetGrain<IFunctionRevisionCoordinatorGrain>(key.ToGrainKey())
            .Cast<IGrainManagementExtension>()
            .DeactivateOnIdle();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await IncarnationAsync() == before)
            await Task.Delay(20, timeout.Token);

        async Task<string> IncarnationAsync() => (await Client.GetSnapshotAsync(key)).CoordinatorIncarnation;
    }
}
