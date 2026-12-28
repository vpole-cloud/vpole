// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     Sends the OpenTelemetry data of a user application to the telemetry collector of the cluster, unless the user has
///     set an own endpoint. The collector finds the pod by its address and compares it with the deployment in the header,
///     because a new pod can get the address of a deleted one. The header is no secret and gives no rights.
/// </summary>
/// <param name="Host">Name of the receiver in the cluster.</param>
/// <param name="ResourceDeploymentId">The deployment that the pods belong to.</param>
public sealed record WorkloadOtlpEnvironment(
    string Host,
    string ResourceDeploymentId
)
{
    public const string DeploymentHeader = "x-vpole-deployment";

    private const string Prefix = "OTEL_EXPORTER_OTLP_";
    private const string Endpoint = "ENDPOINT";
    private const string Protocol = "PROTOCOL";
    private const string Headers = "HEADERS";
    private const string Grpc = "grpc";
    private const string Http = "http/protobuf";
    private static readonly string[] Signals = ["TRACES", "METRICS", "LOGS"];

    /// <summary>
    ///     The variables of the container with the ones of the collector. A name that is already there is replaced and does
    ///     not appear twice. Nothing here depends on a telemetry binding, because a new value restarts the pods.
    /// </summary>
    /// <param name="environment">What the container has already, with a plain value or a reference.</param>
    /// <param name="literals">
    ///     Variables that the container gets from a ConfigMap, where Kubernetes does not expand <c>$(NAME)</c>.
    /// </param>
    public IReadOnlyList<V1EnvVar> AddTo(
        IReadOnlyList<V1EnvVar> environment,
        IReadOnlyDictionary<string, string> literals)
    {
        var known = literals.ToDictionary(
            pair => pair.Key,
            pair => new V1EnvVar { Name = pair.Key, Value = pair.Value.Replace("$", "$$", StringComparison.Ordinal) },
            StringComparer.Ordinal);
        foreach (var variable in environment)
            known[variable.Name] = variable;
        if (known.ContainsKey(Prefix + Endpoint))
            return environment;

        var added = new List<V1EnvVar>();
        var protocol = known.GetValueOrDefault(Prefix + Protocol);
        // A signal with an own endpoint and no protocol uses the default of its SDK, and a common one would replace that.
        var perSignal = protocol is null && Signals.Any(signal =>
            known.ContainsKey($"{Prefix}{signal}_{Endpoint}") && !known.ContainsKey($"{Prefix}{signal}_{Protocol}"));
        if (protocol is null && !perSignal)
            added.Add(new V1EnvVar { Name = Prefix + Protocol, Value = Http });
        var grpc = protocol?.Value == Grpc;
        added.Add(new V1EnvVar { Name = Prefix + Endpoint, Value = Address(grpc) });
        added.AddRange(WithHeader(Prefix, known));
        foreach (var signal in Signals)
        {
            var prefix = $"{Prefix}{signal}_";
            if (known.ContainsKey(prefix + Endpoint))
                continue;
            if (perSignal && !known.ContainsKey(prefix + Protocol))
                added.Add(new V1EnvVar { Name = prefix + Protocol, Value = Http });
            // The other protocol has another port, and a signal's own HTTP endpoint is used without adding a path.
            if (known.GetValueOrDefault(prefix + Protocol)?.Value is { } own && (own == Grpc) != grpc)
                added.Add(
                    new V1EnvVar
                    {
                        Name = prefix + Endpoint,
                        Value = own == Grpc ? Address(true) : $"{Address(false)}/v1/{signal.ToLowerInvariant()}",
                    });
            // The headers of a signal replace the common ones.
            if (known.ContainsKey(prefix + Headers))
                added.AddRange(WithHeader(prefix, known));
        }

        var replaced = added.Select(variable => variable.Name).ToHashSet(StringComparer.Ordinal);
        return [.. environment.Where(variable => !replaced.Contains(variable.Name)), .. added];
    }

    private string Address(bool grpc) => $"http://{Host}:{(grpc ? 4317 : 4318)}";

    private IEnumerable<V1EnvVar> WithHeader(string prefix, Dictionary<string, V1EnvVar> known)
    {
        var name = prefix + Headers;
        var header = $"{DeploymentHeader}={ResourceDeploymentId}";
        var headers = known.GetValueOrDefault(name);
        if (headers?.ValueFrom is { } reference)
        {
            // Kubernetes joins the two values, so vPole does not have to read the Secret. When that is empty, the comma is
            // at the end, where SDKs ignore it. An empty first entry stops an application with the .NET SDK.
            var helper = "VPOLE_" + name;
            yield return new V1EnvVar { Name = helper, ValueFrom = reference };
            yield return new V1EnvVar { Name = name, Value = $"{header},$({helper})" };
            yield break;
        }

        // The .NET SDK does not start with the same name twice, and an own entry can name only a wrong deployment.
        var own = (headers?.Value ?? "").Split(',')
            .Where(entry => !entry.Split('=')[0].Trim().Equals(DeploymentHeader, StringComparison.OrdinalIgnoreCase));
        var others = string.Join(',', own);
        yield return new V1EnvVar
        {
            Name = name, Value = string.IsNullOrWhiteSpace(others) ? header : $"{header},{others}",
        };
    }
}
