// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.DeploymentTargets.Domain;

/// <summary>Named addresses that workloads of one deployment target may need outside their runtime cell.</summary>
public sealed record DeploymentTargetNetworkDestinations(
    ImmutableDictionary<string, DeploymentTargetNetworkDestination> Entries
)
{
    public static DeploymentTargetNetworkDestinations None { get; } = new(
        ImmutableDictionary<string, DeploymentTargetNetworkDestination>.Empty);

    public DeploymentTargetNetworkDestination? Get(string name) =>
        Entries.TryGetValue(name, out var destination) ? destination : null;

    public DeploymentTargetNetworkDestinations Validate()
    {
        ArgumentNullException.ThrowIfNull(Entries);
        foreach (var (name, destination) in Entries)
            if (!DeploymentTargetNetworkSources.IsValidName(name) || destination switch
                {
                    DeploymentTargetPodNetworkDestination pod => !DeploymentTargetPodNetworkDestination.IsValid(
                        pod.Namespace,
                        pod.PodLabels,
                        pod.Ports),
                    DeploymentTargetCidrNetworkDestination cidr => !DeploymentTargetCidrNetworkDestination.IsValid(
                        cidr.Cidrs,
                        cidr.Ports),
                })
                throw new ArgumentException(
                    "Network destination names, addresses and ports must be valid.",
                    nameof(Entries));

        return this;
    }

    public bool EquivalentTo(DeploymentTargetNetworkDestinations other) => Entries.Count == other.Entries.Count &&
        Entries.All(entry => other.Entries.TryGetValue(entry.Key, out var destination) &&
            DeploymentTargetNetworkDestination.Equivalent(entry.Value, destination));
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(DeploymentTargetPodNetworkDestination), typeof(DeploymentTargetCidrNetworkDestination))]
public closed record DeploymentTargetNetworkDestination
{
    public static bool ValidPorts(IReadOnlyCollection<int>? ports) =>
        ports is { Count: > 0 } && ports.All(port => port is >= 1 and <= 65535) &&
        ports.Distinct().Count() == ports.Count;

    public static bool Equivalent(
        DeploymentTargetNetworkDestination first,
        DeploymentTargetNetworkDestination second) => (first, second) switch
    {
        (DeploymentTargetPodNetworkDestination left, DeploymentTargetPodNetworkDestination right) =>
            left.Namespace == right.Namespace && left.Ports.SequenceEqual(right.Ports) &&
            left.PodLabels.Count == right.PodLabels.Count && left.PodLabels.All(label =>
                right.PodLabels.TryGetValue(label.Key, out var value) && value == label.Value),
        (DeploymentTargetCidrNetworkDestination left, DeploymentTargetCidrNetworkDestination right) =>
            left.Cidrs.SequenceEqual(right.Cidrs) && left.Ports.SequenceEqual(right.Ports),
        (DeploymentTargetPodNetworkDestination, DeploymentTargetCidrNetworkDestination)
            or (DeploymentTargetCidrNetworkDestination, DeploymentTargetPodNetworkDestination) => false,
    };
}

/// <summary>Pods selected by both namespace and labels. Ports are the pods' own ports, not Service ports.</summary>
[BsonDiscriminator(nameof(DeploymentTargetPodNetworkDestination))]
public sealed record DeploymentTargetPodNetworkDestination(
    string Namespace,
    ImmutableDictionary<string, string> PodLabels,
    ImmutableList<int> Ports
) : DeploymentTargetNetworkDestination
{
    public static DeploymentTargetPodNetworkDestination Create(
        string namespaceName,
        IReadOnlyDictionary<string, string> podLabels,
        IReadOnlyCollection<int> ports)
    {
        if (!IsValid(namespaceName, podLabels, ports))
            throw new ArgumentException("A pod destination requires a namespace, pod labels and valid ports.");

        return new DeploymentTargetPodNetworkDestination(
            namespaceName,
            podLabels.ToImmutableDictionary(StringComparer.Ordinal),
            ports.Order().ToImmutableList());
    }

    public static bool IsValid(
        string? namespaceName,
        IReadOnlyDictionary<string, string>? podLabels,
        IReadOnlyCollection<int>? ports) => DeploymentTargetPodNetworkSource.IsValidNamespace(namespaceName) &&
        namespaceName == namespaceName!.Trim() && DeploymentTargetPodNetworkSource.IsValid(podLabels) &&
        ValidPorts(ports);
}

/// <summary>Explicit address ranges, for example the addresses of a cluster's API servers.</summary>
[BsonDiscriminator(nameof(DeploymentTargetCidrNetworkDestination))]
public sealed record DeploymentTargetCidrNetworkDestination(
    ImmutableList<string> Cidrs,
    ImmutableList<int> Ports
) : DeploymentTargetNetworkDestination
{
    public static DeploymentTargetCidrNetworkDestination Create(
        IReadOnlyCollection<string> cidrs,
        IReadOnlyCollection<int> ports)
    {
        if (!IsValid(cidrs, ports))
            throw new ArgumentException("A CIDR destination requires bounded IP networks and valid ports.");

        return new DeploymentTargetCidrNetworkDestination(
            cidrs.Select(cidr => IPNetwork.Parse(cidr).ToString()).Order(StringComparer.Ordinal).ToImmutableList(),
            ports.Order().ToImmutableList());
    }

    public static bool IsValid(IReadOnlyCollection<string>? cidrs, IReadOnlyCollection<int>? ports) =>
        cidrs is { Count: > 0 } && cidrs.All(DeploymentTargetCidrNetworkSource.IsValid) && ValidPorts(ports);
}
