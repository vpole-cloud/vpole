// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;

namespace Pole.Features.Secrets.Application.Commands;

internal static class SecretCommandRegistration
{
    /// <summary>
    ///     The resources that the commands on bindings change besides the Secret: the consumer of a stored binding, and the
    ///     Secret itself when a provider manages it.
    /// </summary>
    internal static IServiceCollection AddSecretCommandAuthorization(this IServiceCollection services)
    {
        services.AddScoped<AuthorizedSecretBindings>();
        services.AddScoped<SecretBindingConsumerTargets>();
        return services.AddStoredResourceTargets<BindSecret, ManagedSecretTargets>()
            .AddStoredResourceTargets<ConfigureSecretBinding, NamedSecretBindingTargets<ConfigureSecretBinding>>()
            .AddStoredResourceTargets<RemoveSecretBinding, NamedSecretBindingTargets<RemoveSecretBinding>>();
    }

    internal static IServiceCollection AddSecretCommands(this IServiceCollection services) => services
        .AddScoped<SecretCreation>()
        .AddScoped<SecretRotation>()
        .AddScoped<SecretDeletion>()
        .AddScoped<SecretBindingWrites>()
        .AddScoped<SecretCommandTransaction>();
}
