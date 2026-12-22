// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>Answers that Git owns every Secret binding, and passes all other calls to the real service.</summary>
public class GitOwnedSecretBindings : DispatchProxy
{
    private IGitOpsMutations inner = null!;

    internal static void ReplaceIn(IServiceCollection services)
    {
        var real = services.Last(service => service.ServiceType == typeof(IGitOpsMutations));
        services.Replace(
            ServiceDescriptor.Describe(
                typeof(IGitOpsMutations),
                provider =>
                {
                    var proxy = Create<IGitOpsMutations, GitOwnedSecretBindings>();
                    ((GitOwnedSecretBindings)(object)proxy).inner = (IGitOpsMutations)(
                        real.ImplementationFactory?.Invoke(provider) ??
                        ActivatorUtilities.CreateInstance(provider, real.ImplementationType!));
                    return proxy;
                },
                real.Lifetime));
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        args?[0] is AuthorizeGitResourceMutationRequest { Kind: "SecretBinding" }
            ? Task.FromResult(false)
            : targetMethod!.Invoke(inner, args);
}
