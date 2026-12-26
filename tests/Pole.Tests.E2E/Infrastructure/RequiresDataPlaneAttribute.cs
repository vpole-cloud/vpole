// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>
/// Marks a scenario that needs workloads to really run: images, SQL, ingress traffic, pod logs, Harbor or
/// BuildKit. It carries the <c>Requires=DataPlane</c> trait, which stub runs exclude, and fails the
/// scenario when a stub run selects it anyway.
/// </summary>
[TraitDiscoverer("Pole.Tests.E2E.Infrastructure.RequiresDataPlaneDiscoverer", "Pole.Tests.E2E")]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresDataPlaneAttribute : BeforeAfterTestAttribute, ITraitAttribute
{
    public const string Trait = "Requires";
    public const string Value = "DataPlane";

    public override void Before(MethodInfo methodUnderTest)
    {
        if (E2eKubernetes.ResolveMode() != E2eKubernetesMode.Lab)
            throw new InvalidOperationException(
                $"{methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name} needs running workloads. " +
                $"Run it with {E2eKubernetes.ModeEnvironmentVariable}=lab; stub runs exclude {Trait}={Value}.");
    }
}

/// <summary>Reports the trait of <see cref="RequiresDataPlaneAttribute"/>.</summary>
public sealed class RequiresDataPlaneDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        yield return new KeyValuePair<string, string>(
            RequiresDataPlaneAttribute.Trait,
            RequiresDataPlaneAttribute.Value);
    }
}
