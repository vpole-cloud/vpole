// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;

namespace Pole.Testing.Kubernetes;

/// <summary>
/// An in-memory Kubernetes API server for tests that need API semantics without a cluster.
/// </summary>
/// <remarks>
/// <para>
/// The fake stores objects and applies the server rules that production code depends on: server-owned
/// metadata, optimistic concurrency, delete preconditions, finalizers, status and scale
/// subresources, selectors, pagination and watches. No controller runs unless a host calls
/// <see cref="SimulateControllers"/>: in unit tests workload readiness, namespace finalization and other
/// cluster behavior happen only when a test calls the matching method.
/// </para>
/// <para>
/// Creating an object requires its namespace, as on a real cluster: call <see cref="AddNamespace"/>
/// first. The fake does not validate object schemas or authorize requests; manifest tests and live
/// lab tests cover those boundaries.
/// </para>
/// </remarks>
public sealed partial class FakeKubernetesApi
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string ApiVersion, string Plural), FakeKubernetesResourceType> _types = new();
    private readonly Dictionary<ObjectKey, JsonObject> _objects = new();
    private readonly List<FakeKubernetesRequest> _requests = [];
    private readonly List<Interception> _interceptions = [];
    private readonly Dictionary<(string Namespace, string Pod), string> _podLogs = new();
    private readonly TimeProvider _time;

    public FakeKubernetesApi(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        foreach (var type in FakeKubernetesResourceType.BuiltIns())
            _types[(type.ApiVersion, type.Plural)] = type;
    }

    /// <summary>The requests received so far, in arrival order.</summary>
    public IReadOnlyList<FakeKubernetesRequest> Requests
    {
        get
        {
            lock (_lock)
                return _requests.ToArray();
        }
    }

    /// <summary>The latest resource version assigned by the fake.</summary>
    public long ResourceVersion
    {
        get
        {
            lock (_lock)
                return _resourceVersion;
        }
    }

    /// <summary>Serves a custom resource, such as a CloudNativePG <c>Cluster</c>.</summary>
    public FakeKubernetesApi RegisterCustomResource(
        string group,
        string version,
        string plural,
        string kind,
        bool namespaced = true,
        bool statusSubresource = true)
    {
        var type = new FakeKubernetesResourceType(group, version, plural, kind, namespaced, statusSubresource, false);
        lock (_lock)
            _types[(type.ApiVersion, type.Plural)] = type;
        return this;
    }

    /// <summary>Creates a client that reaches this fake through the production handlers.</summary>
    public k8s.Kubernetes CreateClient() => new(
        new KubernetesClientConfiguration { Host = "http://fake-kubernetes.test" },
        [.. KubernetesAnswerLimits.CreateHandlers(), new Handler(this)]);

    /// <summary>Holds the next matching request until <see cref="FakeKubernetesGate.Release"/>.</summary>
    public FakeKubernetesGate Gate(
        Func<FakeKubernetesRequest, bool> match,
        FakeKubernetesGatePoint point = FakeKubernetesGatePoint.BeforeHandling)
    {
        var gate = new FakeKubernetesGate();
        lock (_lock)
            _interceptions.Add(new Interception(match, point, 1, null, gate, null));
        return gate;
    }

    /// <summary>Answers matching requests with a Kubernetes error status before any state changes.</summary>
    /// <param name="match">Selects the requests to fail.</param>
    /// <param name="status">The HTTP status of the error.</param>
    /// <param name="times">How many matching requests fail.</param>
    /// <param name="message">The status message, for example one that echoes submitted values.</param>
    public void Fail(
        Func<FakeKubernetesRequest, bool> match,
        HttpStatusCode status,
        int times = 1,
        string? message = null) => Respond(
        match,
        status,
        Status(status, Reason(status), message ?? "Injected failure.").ToJsonString(),
        times);

    /// <summary>
    /// Answers matching requests with <paramref name="body"/> instead of handling them, for responses a
    /// real API server would not produce.
    /// </summary>
    public void Respond(
        Func<FakeKubernetesRequest, bool> match,
        HttpStatusCode status,
        string body,
        int times = 1)
    {
        var response = new FakeKubernetesResponse(status, Json, body, null);
        lock (_lock)
            _interceptions.Add(
                new Interception(match, FakeKubernetesGatePoint.BeforeHandling, times, response, null, null));
    }

    /// <summary>
    /// Answers the next matching request with a body that the test writes itself, so that it can stall or break off.
    /// </summary>
    public void Respond(
        Func<FakeKubernetesRequest, bool> match,
        HttpStatusCode status,
        Stream body)
    {
        var response = new FakeKubernetesResponse(status, Json, null, body);
        lock (_lock)
            _interceptions.Add(
                new Interception(match, FakeKubernetesGatePoint.BeforeHandling, 1, response, null, null));
    }

    /// <summary>
    /// Fails matching requests in transport, as an unreachable API server would; state does not change.
    /// </summary>
    public void Disconnect(Func<FakeKubernetesRequest, bool>? match = null, int times = int.MaxValue) => Break(
        match ?? (_ => true),
        () => new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Connection refused (fake-kubernetes.test:80)"),
        times);

    /// <summary>Fails matching requests in transport with a new <paramref name="failure"/>; state does not change.</summary>
    public void Break(
        Func<FakeKubernetesRequest, bool> match,
        Func<Exception> failure,
        int times = int.MaxValue)
    {
        lock (_lock)
            _interceptions.Add(
                new Interception(match, FakeKubernetesGatePoint.BeforeHandling, times, null, null, failure));
    }

    /// <summary>Handles every request normally again.</summary>
    public void Restore()
    {
        lock (_lock)
            _interceptions.Clear();
    }

    /// <summary>Sets the text returned for the pod's log subresource.</summary>
    public void SetPodLog(
        string ns,
        string pod,
        string text)
    {
        lock (_lock)
            _podLogs[(ns, pod)] = text;
    }

    /// <summary>Stores an active namespace, as cluster setup or another client would have created it.</summary>
    public FakeKubernetesApi AddNamespace(string name)
    {
        Seed(
            new V1Namespace
                { Metadata = new V1ObjectMeta { Name = name }, Status = new V1NamespaceStatus { Phase = "Active" } });
        return this;
    }

    /// <summary>Stores an object as if another client created it, keeping its status and finalizers.</summary>
    public T Seed<T>(T item)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        KubernetesJson.Deserialize<T>(Seed(ToJson(item, TypeOf<T>())).ToJsonString());

    /// <summary>Stores an object of a registered type; <c>apiVersion</c> and <c>kind</c> identify the type.</summary>
    public JsonObject Seed(JsonObject item)
    {
        lock (_lock)
        {
            var type = TypeOf(item);
            var candidate = (JsonObject)item.DeepClone();
            var metadata = Metadata(candidate);
            var key = Key(type, metadata["namespace"]?.GetValue<string>(), metadata["name"]?.GetValue<string>());
            if (_objects.ContainsKey(key))
                throw new InvalidOperationException($"{type.Kind} '{key.Name}' already exists in the fake.");
            metadata["uid"] ??= Guid.NewGuid().ToString();
            metadata["creationTimestamp"] ??= Timestamp();
            ApplyDefaults(type, candidate);
            if (type.HasStatus)
                metadata["generation"] ??= 1;
            return Store(type, key, candidate, previous: null);
        }
    }

    /// <summary>Reads the stored object, or <see langword="null"/> when it does not exist.</summary>
    public T? Get<T>(string? ns, string name)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var item = Get(TypeOf<T>(), ns, name);
        return item is null ? null : KubernetesJson.Deserialize<T>(item.ToJsonString());
    }

    /// <summary>Lists stored objects of the type, in one namespace or in all of them, ordered by name.</summary>
    public IReadOnlyList<T> List<T>(string? ns = null)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var type = TypeOf<T>();
        lock (_lock)
        {
            return _objects.Where(entry => entry.Key.ApiVersion == type.ApiVersion && entry.Key.Plural == type.Plural)
                .Where(entry => ns is null || entry.Key.Namespace == ns)
                .OrderBy(entry => $"{entry.Key.Namespace}/{entry.Key.Name}", StringComparer.Ordinal)
                .Select(entry => KubernetesJson.Deserialize<T>(entry.Value.ToJsonString()))
                .ToArray();
        }
    }

    /// <summary>Lists stored objects of a registered type, in one namespace or in all of them, ordered by name.</summary>
    public IReadOnlyList<JsonObject> List(
        string apiVersion,
        string plural,
        string? ns = null)
    {
        lock (_lock)
        {
            var type = Type(apiVersion, plural);
            return _objects.Where(entry => entry.Key.ApiVersion == type.ApiVersion && entry.Key.Plural == type.Plural)
                .Where(entry => ns is null || entry.Key.Namespace == ns)
                .OrderBy(entry => $"{entry.Key.Namespace}/{entry.Key.Name}", StringComparer.Ordinal)
                .Select(entry => entry.Value.DeepClone().AsObject())
                .ToArray();
        }
    }

    /// <summary>Reads a stored object of a registered type.</summary>
    public JsonObject? Get(
        string apiVersion,
        string plural,
        string? ns,
        string name) => Get(Type(apiVersion, plural), ns, name);

    /// <summary>
    /// Changes a stored object as a controller or another actor would, including its status.
    /// </summary>
    /// <returns>The stored object, or <see langword="null"/> when removing its last finalizer deleted it.</returns>
    public T? Modify<T>(
        string? ns,
        string name,
        Action<T> change)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var type = TypeOf<T>();
        lock (_lock)
        {
            var key = Key(type, ns, name);
            var existing = _objects.GetValueOrDefault(key) ??
                throw new InvalidOperationException($"{type.Kind} '{name}' does not exist in the fake.");
            var typed = KubernetesJson.Deserialize<T>(existing.ToJsonString());
            change(typed);
            var result = Commit(type, key, existing, ToJson(typed, type), CommitScope.Everything);
            return result is null ? null : KubernetesJson.Deserialize<T>(result.ToJsonString());
        }
    }

    /// <summary>Changes a stored object of a registered type as a controller or another actor would.</summary>
    /// <returns>The stored object, or <see langword="null"/> when removing its last finalizer deleted it.</returns>
    public JsonObject? Modify(
        string apiVersion,
        string plural,
        string? ns,
        string name,
        Action<JsonObject> change)
    {
        lock (_lock)
        {
            var type = Type(apiVersion, plural);
            var key = Key(type, ns, name);
            var existing = _objects.GetValueOrDefault(key) ??
                throw new InvalidOperationException($"{type.Kind} '{name}' does not exist in the fake.");
            var candidate = (JsonObject)existing.DeepClone();
            change(candidate);
            return Commit(type, key, existing, candidate, CommitScope.Everything)?.DeepClone().AsObject();
        }
    }

    /// <summary>
    /// Deletes a stored object as another actor would. Finalizers and namespace termination still apply.
    /// </summary>
    public void Delete<T>(string? ns, string name)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var type = TypeOf<T>();
        lock (_lock)
        {
            var key = Key(type, ns, name);
            var existing = _objects.GetValueOrDefault(key) ??
                throw new InvalidOperationException($"{type.Kind} '{name}' does not exist in the fake.");
            RequestDeletion(type, key, existing);
        }
    }

    /// <summary>
    /// Finishes deleting a terminating namespace: its objects are removed and then the namespace itself.
    /// </summary>
    public void CompleteNamespaceDeletion(string name)
    {
        lock (_lock)
        {
            var namespaceType = Type("v1", "namespaces");
            var key = Key(namespaceType, null, name);
            var existing = _objects.GetValueOrDefault(key) ??
                throw new InvalidOperationException($"Namespace '{name}' does not exist in the fake.");
            if (existing["metadata"]?["deletionTimestamp"] is null)
                throw new InvalidOperationException($"Namespace '{name}' is not terminating.");
            foreach (var (contained, item) in _objects.Where(entry => entry.Key.Namespace == name).ToArray())
                Remove(_types[(contained.ApiVersion, contained.Plural)], contained, item);
            Remove(namespaceType, key, existing);
        }
    }

    /// <summary>
    /// Handles one REST request. Hosts other than <see cref="CreateClient"/> can serve the same state.
    /// </summary>
    public async Task<FakeKubernetesResponse> HandleAsync(
        string method,
        string pathAndQuery,
        string? contentType,
        string? body,
        CancellationToken cancellationToken = default)
    {
        var request = Parse(method, pathAndQuery, contentType, body);
        lock (_lock)
            _requests.Add(request);
        // Interceptions apply in registration order until one of them answers the request.
        while (Take(request, FakeKubernetesGatePoint.BeforeHandling) is { } before)
        {
            if (before.Failure is { } failure)
                throw failure();
            if (before.Response is { } injected)
                return request.Answer(injected);
            await before.Gate!.PassAsync(cancellationToken);
        }

        FakeKubernetesResponse response;
        lock (_lock)
        {
            response = request.Answer(Handle(request));
            ReconcileAfter(request, response);
        }

        while (Take(request, FakeKubernetesGatePoint.AfterHandling) is { } after)
            await after.Gate!.PassAsync(cancellationToken);
        return response;
    }

    private Interception? Take(FakeKubernetesRequest request, FakeKubernetesGatePoint point)
    {
        using var scope = _lock.EnterScope();
        var index = _interceptions.FindIndex(item => item.Point == point && item.Match(request));
        if (index < 0)
            return null;
        var interception = _interceptions[index];
        if (interception.Remaining <= 1)
            _interceptions.RemoveAt(index);
        else
            _interceptions[index] = interception with { Remaining = interception.Remaining - 1 };
        return interception;
    }

    private FakeKubernetesRequest Parse(
        string method,
        string pathAndQuery,
        string? contentType,
        string? body)
    {
        var separator = pathAndQuery.IndexOf('?');
        var path = separator < 0 ? pathAndQuery : pathAndQuery[..separator];
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (separator >= 0)
        {
            foreach (var parameter in pathAndQuery[(separator + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = parameter.Split('=', 2);
                query[Unescape(parts[0])] = parts.Length == 2 ? Unescape(parts[1]) : "";
            }
        }

        lock (_lock)
            return new FakeKubernetesRequest(method.ToUpperInvariant(), path, query, contentType, body, Route(path));
    }

    private FakeKubernetesRoute? Route(string path)
    {
        var segments = path.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        string apiVersion;
        string[] rest;
        if (segments is ["api", var coreVersion, ..])
            (apiVersion, rest) = (coreVersion, segments[2..]);
        else if (segments is ["apis", var group, var version, ..])
            (apiVersion, rest) = ($"{group}/{version}", segments[3..]);
        else
            return null;
        if (rest is ["namespaces", var ns, var plural, ..] &&
            _types.TryGetValue((apiVersion, plural), out var namespaced) && namespaced.Namespaced)
        {
            return rest.Length > 5 ? null : new FakeKubernetesRoute(namespaced, ns, At(rest, 3), At(rest, 4));
        }

        if (rest.Length is 0 or > 3 || !_types.TryGetValue((apiVersion, rest[0]), out var type))
            return null;
        // A namespaced resource without a namespace is only addressable as an all-namespaces collection.
        if (type.Namespaced && rest.Length > 1)
            return null;
        return new FakeKubernetesRoute(type, null, At(rest, 1), At(rest, 2));
    }

    private FakeKubernetesResourceType TypeOf<T>()
    {
        var entity = typeof(T).GetCustomAttribute<KubernetesEntityAttribute>() ??
            throw new InvalidOperationException($"{typeof(T).Name} is not a Kubernetes entity.");
        var apiVersion = string.IsNullOrEmpty(entity.Group) ? entity.ApiVersion : $"{entity.Group}/{entity.ApiVersion}";
        return Type(apiVersion, entity.PluralName);
    }

    private FakeKubernetesResourceType TypeOf(JsonObject item)
    {
        var apiVersion = item["apiVersion"]?.GetValue<string>();
        var kind = item["kind"]?.GetValue<string>();
        lock (_lock)
        {
            return _types.Values.SingleOrDefault(type => type.ApiVersion == apiVersion && type.Kind == kind) ??
                throw new InvalidOperationException($"The fake does not serve {apiVersion} {kind}.");
        }
    }

    private FakeKubernetesResourceType Type(string apiVersion, string plural)
    {
        lock (_lock)
        {
            return _types.GetValueOrDefault((apiVersion, plural)) ??
                throw new InvalidOperationException($"The fake does not serve {apiVersion} {plural}.");
        }
    }

    private JsonObject? Get(
        FakeKubernetesResourceType type,
        string? ns,
        string name)
    {
        lock (_lock)
            return _objects.GetValueOrDefault(Key(type, ns, name))?.DeepClone() as JsonObject;
    }

    private static JsonObject ToJson<T>(T item, FakeKubernetesResourceType type)
    {
        var json = JsonNode.Parse(KubernetesJson.Serialize(item))!.AsObject();
        json["apiVersion"] = type.ApiVersion;
        json["kind"] = type.Kind;
        return json;
    }

    private string Timestamp() =>
        _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? At(string[] segments, int index) => index < segments.Length ? segments[index] : null;

    private static string Unescape(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string Reason(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => "BadRequest",
        HttpStatusCode.Unauthorized => "Unauthorized",
        HttpStatusCode.Forbidden => "Forbidden",
        HttpStatusCode.NotFound => "NotFound",
        HttpStatusCode.MethodNotAllowed => "MethodNotAllowed",
        HttpStatusCode.Conflict => "Conflict",
        HttpStatusCode.Gone => "Expired",
        HttpStatusCode.UnsupportedMediaType => "UnsupportedMediaType",
        HttpStatusCode.UnprocessableEntity => "Invalid",
        HttpStatusCode.TooManyRequests => "TooManyRequests",
        HttpStatusCode.ServiceUnavailable => "ServiceUnavailable",
        HttpStatusCode.GatewayTimeout => "Timeout",
        _ => "InternalError",
    };

    private sealed record Interception(
        Func<FakeKubernetesRequest, bool> Match,
        FakeKubernetesGatePoint Point,
        int Remaining,
        FakeKubernetesResponse? Response,
        FakeKubernetesGate? Gate,
        Func<Exception>? Failure
    );

    private sealed class Handler(
        FakeKubernetesApi api
    ) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = await api.HandleAsync(
                request.Method.Method,
                request.RequestUri!.PathAndQuery,
                request.Content?.Headers.ContentType?.MediaType,
                body,
                cancellationToken);
            HttpContent content = response.Stream is { } stream
                ? new StreamContent(stream)
                : new StringContent(response.Body ?? "", Encoding.UTF8, response.ContentType);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(response.ContentType);
            return new HttpResponseMessage(response.Status) { RequestMessage = request, Content = content };
        }
    }
}
