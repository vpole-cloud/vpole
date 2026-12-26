// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json.Nodes;

namespace Pole.Testing.Kubernetes;

/// <summary>A request received by <see cref="FakeKubernetesApi"/>, as recorded in its journal.</summary>
public sealed class FakeKubernetesRequest
{
    private readonly IReadOnlyDictionary<string, string> _query;

    internal FakeKubernetesRequest(
        string method,
        string path,
        IReadOnlyDictionary<string, string> query,
        string? contentType,
        string? body,
        FakeKubernetesRoute? route)
    {
        Method = method;
        Path = path;
        _query = query;
        ContentType = contentType;
        Body = body;
        Route = route;
        Verb = (method, route?.Name) switch
        {
            ("GET", null) => IsTrue(QueryValue("watch")) ? "watch" : "list",
            ("GET", _) => "get",
            ("POST", _) => "create",
            ("PUT", _) => "update",
            ("PATCH", _) => "patch",
            ("DELETE", null) => "deletecollection",
            ("DELETE", _) => "delete",
            _ => method.ToLowerInvariant(),
        };
    }

    public string Method { get; }
    public string Path { get; }
    public string? ContentType { get; }
    public string? Body { get; }

    /// <summary>The Kubernetes verb: get, list, watch, create, update, patch, delete or deletecollection.</summary>
    public string Verb { get; }

    public string? Resource => Route?.Type.Plural;
    public string? Namespace => Route?.Namespace;
    public string? Name => Route?.Name;
    public string? Subresource => Route?.Subresource;
    internal FakeKubernetesRoute? Route { get; }

    public JsonNode? Json => string.IsNullOrEmpty(Body) ? null : JsonNode.Parse(Body);

    /// <summary>The status the fake answered with, once the request has been handled.</summary>
    public HttpStatusCode? ResponseStatus { get; private set; }

    public string? QueryValue(string key) => _query.GetValueOrDefault(key);

    public bool Is(
        string verb,
        string resource,
        string? name = null) => Verb == verb && Resource == resource && (name is null || Name == name);

    public override string ToString() => $"{Verb} {Path}";

    internal FakeKubernetesResponse Answer(FakeKubernetesResponse response)
    {
        ResponseStatus = response.Status;
        return response;
    }

    internal static bool IsTrue(string? value) => value is not null &&
        (value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A response produced by <see cref="FakeKubernetesApi"/>; watches carry a stream instead of a body.</summary>
public sealed record FakeKubernetesResponse(
    HttpStatusCode Status,
    string ContentType,
    string? Body,
    Stream? Stream
);

/// <summary>Where a <see cref="FakeKubernetesGate"/> holds its request.</summary>
public enum FakeKubernetesGatePoint
{
    /// <summary>Before the API reads or changes state.</summary>
    BeforeHandling,

    /// <summary>After the change is stored, before the client receives the response.</summary>
    AfterHandling,
}

/// <summary>Holds one matching request until the test releases it.</summary>
public sealed class FakeKubernetesGate
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a matching request reaches the gate.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    internal async Task PassAsync(CancellationToken cancellationToken)
    {
        _reached.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken);
    }
}

internal sealed record FakeKubernetesRoute(
    FakeKubernetesResourceType Type,
    string? Namespace,
    string? Name,
    string? Subresource
);
