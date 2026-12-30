// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Pole.Features.Core.Kubernetes;

/// <summary>The init container of web services, functions and Redis that waits for their network policy.</summary>
public sealed class NetworkPolicyWaitOptions
{
    public const string SectionName = "Kubernetes:NetworkPolicyWait";

    /// <summary>An image with BusyBox, for clusters that use their own registry.</summary>
    [Required]
    public string Image { get; set; } = NetworkPolicyWait.DefaultImage;
}

public static class NetworkPolicyWaitRegistration
{
    public static IServiceCollection AddNetworkPolicyWait(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<NetworkPolicyWaitOptions>()
            .Bind(configuration.GetSection(NetworkPolicyWaitOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }
}
