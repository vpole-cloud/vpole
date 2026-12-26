// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pole.Testing.Kubernetes;

public sealed partial class FakeKubernetesApi
{
    private const string Json = "application/json";
    private readonly List<StoredEvent> _events = [];
    private readonly List<FakeKubernetesWatch> _watches = [];

    private readonly List<FakeKubernetesLogStream> _followedLogs = [];

    // History starts at the first version, so a watch from an older one is expired as on a real cluster.
    private const long FirstResourceVersion = 1000;
    private long _compactedBefore = FirstResourceVersion;
    private long _resourceVersion = FirstResourceVersion;
    private int _allocatedAddresses;

    /// <summary>Sends a bookmark with the current resource version to watches that allow bookmarks.</summary>
    public void SendBookmarks()
    {
        lock (_lock)
        {
            foreach (var watch in _watches.Where(watch => watch.Bookmarks))
            {
                watch.Send(
                    "BOOKMARK",
                    new JsonObject
                    {
                        ["apiVersion"] = watch.Type.ApiVersion,
                        ["kind"] = watch.Type.Kind,
                        ["metadata"] = new JsonObject { ["resourceVersion"] = Version(_resourceVersion) },
                    });
            }
        }
    }

    /// <summary>Ends every open watch, as an API server does when a watch times out.</summary>
    public void CloseWatches()
    {
        lock (_lock)
        {
            foreach (var watch in _watches)
                watch.Complete();
            _watches.Clear();
            foreach (var log in _followedLogs)
                log.End();
            _followedLogs.Clear();
        }
    }

    /// <summary>
    /// Forgets the event history: watches from any earlier resource version receive 410 Gone.
    /// </summary>
    public void CompactWatchHistory()
    {
        lock (_lock)
        {
            _events.Clear();
            _compactedBefore = _resourceVersion;
        }
    }

    private FakeKubernetesResponse Handle(FakeKubernetesRequest request)
    {
        try
        {
            return Dispatch(request);
        }
        catch (NotSupportedException exception)
        {
            return Error(HttpStatusCode.BadRequest, "BadRequest", exception.Message);
        }
    }

    private FakeKubernetesResponse Dispatch(FakeKubernetesRequest request)
    {
        if (request is { Method: "GET", Path: "/version" or "/version/" })
            return new FakeKubernetesResponse(HttpStatusCode.OK, Json, ServerVersion().ToJsonString(), null);
        if (request.Route is not { } route)
            return Error(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource");
        if (route.Type is { BuiltIn: true, Plural: "selfsubjectaccessreviews" })
            return request.Verb == "create" && route.Name is null
                ? Review(request)
                : Error(
                    HttpStatusCode.MethodNotAllowed,
                    "MethodNotAllowed",
                    "the server does not allow this method on the requested resource");
        if (route.Type.Namespaced && route.Namespace is null && request.Verb is not ("list" or "watch"))
            return Error(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource");
        return (request.Verb, route.Subresource) switch
        {
            ("get", null) => Read(route),
            ("get", "status") when route.Type.HasStatus => Read(route),
            ("get", "scale") when route.Type.HasScale => ReadScale(route),
            ("get", "log") when route.Type.Plural == "pods" => ReadLog(route, request),
            ("list", null) => List(route, request),
            ("watch", null) => Watch(route, request),
            ("create", null) when route.Name is null => Create(route, request),
            ("update", null) => Update(route, request, CommitScope.Main),
            ("update", "status") when route.Type.HasStatus => Update(route, request, CommitScope.Status),
            ("update", "scale") when route.Type.HasScale => UpdateScale(route, request),
            ("patch", null) => Patch(route, request, CommitScope.Main),
            ("patch", "status") when route.Type.HasStatus => Patch(route, request, CommitScope.Status),
            ("delete", null) => Delete(route, request),
            ("deletecollection", null) => DeleteCollection(route, request),
            _ => Error(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource"),
        };
    }

    private static JsonObject ServerVersion() => new()
    {
        ["major"] = "1",
        ["minor"] = "35",
        ["gitVersion"] = "v1.35.0-fake",
        ["platform"] = "linux/amd64",
    };

    /// <summary>Answers an access review: the fake does not authorize, so every action is allowed.</summary>
    private static FakeKubernetesResponse Review(FakeKubernetesRequest request)
    {
        if (ParseObject(request) is not { } review)
            return Error(HttpStatusCode.BadRequest, "BadRequest", "the request body must be a JSON object");
        review["apiVersion"] = "authorization.k8s.io/v1";
        review["kind"] = "SelfSubjectAccessReview";
        review["metadata"] = new JsonObject { ["creationTimestamp"] = null };
        review["status"] = new JsonObject { ["allowed"] = true };
        return Ok(HttpStatusCode.Created, review);
    }

    private FakeKubernetesResponse Read(FakeKubernetesRoute route) => _objects.TryGetValue(Key(route), out var item)
        ? Ok(HttpStatusCode.OK, item)
        : NotFound(route);

    private FakeKubernetesResponse ReadScale(FakeKubernetesRoute route)
    {
        if (!_objects.TryGetValue(Key(route), out var item))
            return NotFound(route);
        var metadata = Metadata(item);
        var selector = item["spec"]?["selector"]?["matchLabels"] as JsonObject;
        var scale = new JsonObject
        {
            ["apiVersion"] = "autoscaling/v1",
            ["kind"] = "Scale",
            ["metadata"] = new JsonObject
            {
                ["name"] = metadata["name"]?.DeepClone(),
                ["namespace"] = metadata["namespace"]?.DeepClone(),
                ["uid"] = metadata["uid"]?.DeepClone(),
                ["resourceVersion"] = metadata["resourceVersion"]?.DeepClone(),
                ["creationTimestamp"] = metadata["creationTimestamp"]?.DeepClone(),
            },
            ["spec"] = new JsonObject { ["replicas"] = item["spec"]?["replicas"]?.DeepClone() ?? 1 },
            ["status"] = new JsonObject
            {
                ["replicas"] = item["status"]?["replicas"]?.DeepClone() ?? 0,
                ["selector"] = selector is null
                    ? null
                    : string.Join(",", selector.Select(label => $"{label.Key}={label.Value?.GetValue<string>()}")),
            },
        };
        return new FakeKubernetesResponse(HttpStatusCode.OK, Json, scale.ToJsonString(), null);
    }

    /// <summary>
    /// Returns the pod's log, honoring <c>tailLines</c> and <c>timestamps</c> as the kubelet does; with
    /// <c>follow</c> the stream stays open until the client leaves or the pod is gone.
    /// </summary>
    private FakeKubernetesResponse ReadLog(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        if (!_objects.TryGetValue(Key(route), out var pod))
            return NotFound(route);
        var text = _podLogs.GetValueOrDefault((route.Namespace!, route.Name!), "");
        IEnumerable<string> lines = text.Split('\n');
        if (lines.LastOrDefault() == "")
            lines = lines.SkipLast(1);
        if (int.TryParse(request.QueryValue("tailLines"), CultureInfo.InvariantCulture, out var tail))
            lines = lines.TakeLast(tail);
        if (request.QueryValue("timestamps") == "true")
        {
            var started = DateTime.Parse(
                (pod["status"]?["startTime"] ?? pod["metadata"]?["creationTimestamp"])?.GetValue<string>() ??
                Timestamp(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            var stamp = started.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'00Z'", CultureInfo.InvariantCulture);
            lines = lines.Select(line => $"{stamp} {line}");
        }

        var body = string.Concat(lines.Select(line => line + "\n"));
        if (request.QueryValue("follow") != "true")
            return new FakeKubernetesResponse(HttpStatusCode.OK, "text/plain", body, null);
        var followed = new FakeKubernetesLogStream(
            route.Namespace!,
            route.Name!,
            Encoding.UTF8.GetBytes(body),
            stream =>
            {
                lock (_lock)
                    _followedLogs.Remove(stream);
            });
        _followedLogs.Add(followed);
        return new FakeKubernetesResponse(HttpStatusCode.OK, "text/plain", null, followed);
    }

    private FakeKubernetesResponse List(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        var labels = FakeKubernetesSelectors.Labels(request.QueryValue("labelSelector"));
        var fields = FakeKubernetesSelectors.Fields(request.QueryValue("fieldSelector"), route.Type);
        var after = request.QueryValue("continue") is { Length: > 0 } token
            ? Encoding.UTF8.GetString(Convert.FromBase64String(token))
            : null;
        var matching = _objects
            .Where(entry => entry.Key.ApiVersion == route.Type.ApiVersion && entry.Key.Plural == route.Type.Plural)
            .Where(entry => route.Namespace is null || entry.Key.Namespace == route.Namespace)
            .Where(entry => labels(entry.Value) && fields(entry.Value))
            .Select(entry => (Position: $"{entry.Key.Namespace}/{entry.Key.Name}", Item: entry.Value))
            .Where(entry => after is null || string.CompareOrdinal(entry.Position, after) > 0)
            .OrderBy(entry => entry.Position, StringComparer.Ordinal)
            .ToList();
        string? next = null;
        if (int.TryParse(request.QueryValue("limit"), CultureInfo.InvariantCulture, out var limit) && limit > 0 &&
            matching.Count > limit)
        {
            matching = matching[..limit];
            next = Convert.ToBase64String(Encoding.UTF8.GetBytes(matching[^1].Position));
        }

        var items = new JsonArray();
        foreach (var (_, item) in matching)
        {
            var copy = (JsonObject)item.DeepClone();
            // The API server omits kind and apiVersion from built-in list items.
            if (route.Type.BuiltIn)
            {
                copy.Remove("kind");
                copy.Remove("apiVersion");
            }

            items.Add(copy);
        }

        var list = new JsonObject
        {
            ["apiVersion"] = route.Type.ApiVersion,
            ["kind"] = route.Type.Kind + "List",
            ["metadata"] = new JsonObject
            {
                ["resourceVersion"] = Version(_resourceVersion),
                ["continue"] = next,
            },
            ["items"] = items,
        };
        return new FakeKubernetesResponse(HttpStatusCode.OK, Json, list.ToJsonString(), null);
    }

    private FakeKubernetesResponse Watch(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        var watch = new FakeKubernetesWatch(
            route.Type,
            route.Namespace,
            FakeKubernetesSelectors.Labels(request.QueryValue("labelSelector")),
            FakeKubernetesSelectors.Fields(request.QueryValue("fieldSelector"), route.Type),
            FakeKubernetesRequest.IsTrue(request.QueryValue("allowWatchBookmarks")),
            closed =>
            {
                lock (_lock)
                    _watches.Remove(closed);
            });
        var requested = request.QueryValue("resourceVersion");
        if (string.IsNullOrEmpty(requested) || requested == "0")
        {
            foreach (var (_, item) in _objects
                         .Where(entry => entry.Key.ApiVersion == route.Type.ApiVersion &&
                             entry.Key.Plural == route.Type.Plural)
                         .OrderBy(entry => $"{entry.Key.Namespace}/{entry.Key.Name}", StringComparer.Ordinal))
                watch.Publish("ADDED", item, null);
        }
        else if (!long.TryParse(requested, CultureInfo.InvariantCulture, out var since) || since < _compactedBefore)
        {
            watch.Send(
                "ERROR",
                Status(HttpStatusCode.Gone, "Expired", $"too old resource version: {requested} ({_compactedBefore})"));
            watch.Complete();
            return new FakeKubernetesResponse(HttpStatusCode.OK, Json, null, watch);
        }
        else
        {
            foreach (var stored in _events.Where(stored => stored.Version > since && stored.Type == route.Type))
                watch.Publish(stored.EventType, stored.Current, stored.Previous);
        }

        _watches.Add(watch);
        return new FakeKubernetesResponse(HttpStatusCode.OK, Json, null, watch);
    }

    private FakeKubernetesResponse Create(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        if (ParseObject(request) is not { } candidate)
            return Error(HttpStatusCode.BadRequest, "BadRequest", "the request body must be a JSON object");
        if (TypeMismatch(route.Type, candidate) is { } mismatch)
            return mismatch;
        candidate["apiVersion"] = route.Type.ApiVersion;
        candidate["kind"] = route.Type.Kind;
        var metadata = Metadata(candidate);
        if (metadata["name"] is null && metadata["generateName"]?.GetValue<string>() is { } prefix)
            metadata["name"] = prefix + Guid.NewGuid().ToString("N")[..5];
        if (metadata["name"]?.GetValue<string>() is not { Length: > 0 } name)
            return Error(HttpStatusCode.UnprocessableEntity, "Invalid", "metadata.name: Required value");
        if (route.Type.Namespaced)
        {
            var bodyNamespace = metadata["namespace"]?.GetValue<string>();
            if (bodyNamespace is not null && bodyNamespace != route.Namespace)
                return Error(
                    HttpStatusCode.BadRequest,
                    "BadRequest",
                    "the namespace of the provided object does not match the namespace sent on the request");
            metadata["namespace"] = route.Namespace;
            if (!_objects.ContainsKey(new ObjectKey("v1", "namespaces", "", route.Namespace!)))
                return Error(
                    HttpStatusCode.NotFound,
                    "NotFound",
                    $"namespaces \"{route.Namespace}\" not found",
                    Type("v1", "namespaces"),
                    route.Namespace);
            if (Terminating(route.Namespace!))
                return Error(
                    HttpStatusCode.Forbidden,
                    "Forbidden",
                    $"unable to create new content in namespace {route.Namespace} because it is being terminated");
        }

        if (metadata["resourceVersion"] is not null)
            return Error(
                HttpStatusCode.InternalServerError,
                "InternalError",
                "resourceVersion should not be set on objects to be created");
        var key = Key(route.Type, route.Namespace, name);
        if (_objects.ContainsKey(key))
            return Error(
                HttpStatusCode.Conflict,
                "AlreadyExists",
                $"{route.Type.Plural} \"{name}\" already exists",
                route.Type,
                name);
        metadata["uid"] = Guid.NewGuid().ToString();
        metadata["creationTimestamp"] = Timestamp();
        metadata.Remove("deletionTimestamp");
        ApplyDefaults(route.Type, candidate);
        if (route.Type.HasStatus)
        {
            metadata["generation"] = 1;
            candidate["status"] = route.Type.Plural switch
            {
                "namespaces" => new JsonObject { ["phase"] = "Active" },
                "pods" => new JsonObject { ["phase"] = "Pending" },
                _ => null,
            };
            if (candidate["status"] is null)
                candidate.Remove("status");
        }

        return Ok(HttpStatusCode.Created, Store(route.Type, key, candidate, previous: null));
    }

    private FakeKubernetesResponse Update(
        FakeKubernetesRoute route,
        FakeKubernetesRequest request,
        CommitScope scope)
    {
        var key = Key(route);
        if (!_objects.TryGetValue(key, out var existing))
            return NotFound(route);
        if (ParseObject(request) is not { } candidate)
            return Error(HttpStatusCode.BadRequest, "BadRequest", "the request body must be a JSON object");
        if (TypeMismatch(route.Type, candidate) is { } mismatch)
            return mismatch;
        var metadata = Metadata(candidate);
        if (metadata["name"]?.GetValue<string>() != route.Name)
            return Error(
                HttpStatusCode.BadRequest,
                "BadRequest",
                $"the name of the object ({metadata["name"]}) does not match the name on the URL ({route.Name})");
        if (route.Type.Namespaced && metadata["namespace"]?.GetValue<string>() is { } ns && ns != route.Namespace)
            return Error(
                HttpStatusCode.BadRequest,
                "BadRequest",
                "the namespace of the provided object does not match the namespace sent on the request");
        var requested = metadata["resourceVersion"]?.GetValue<string>();
        if (string.IsNullOrEmpty(requested) && !route.Type.BuiltIn)
            return Error(
                HttpStatusCode.UnprocessableEntity,
                "Invalid",
                "metadata.resourceVersion: Invalid value: 0x0: must be specified for an update");
        if (Precondition(existing, metadata["uid"]?.GetValue<string>(), requested) is { } conflict)
            return conflict;
        return Ok(HttpStatusCode.OK, Commit(route.Type, key, existing, candidate, scope) ?? existing);
    }

    private FakeKubernetesResponse UpdateScale(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        var key = Key(route);
        if (!_objects.TryGetValue(key, out var existing))
            return NotFound(route);
        if (ParseObject(request) is not { } scale)
            return Error(HttpStatusCode.BadRequest, "BadRequest", "the request body must be a JSON object");
        if (Precondition(
                existing,
                scale["metadata"]?["uid"]?.GetValue<string>(),
                scale["metadata"]?["resourceVersion"]?.GetValue<string>()) is { } conflict)
            return conflict;
        var candidate = (JsonObject)existing.DeepClone();
        var spec = candidate["spec"] as JsonObject ?? new JsonObject();
        spec["replicas"] = scale["spec"]?["replicas"]?.DeepClone();
        candidate["spec"] = spec;
        Commit(route.Type, key, existing, candidate, CommitScope.Main);
        return ReadScale(route);
    }

    private FakeKubernetesResponse Patch(
        FakeKubernetesRoute route,
        FakeKubernetesRequest request,
        CommitScope scope)
    {
        var key = Key(route);
        if (!_objects.TryGetValue(key, out var existing))
            return NotFound(route);
        JsonNode? patched;
        try
        {
            var patch = request.Json;
            patched = request.ContentType switch
            {
                "application/merge-patch+json" => FakeKubernetesPatches.Merge(existing, patch),
                "application/json-patch+json" when patch is JsonArray operations => FakeKubernetesPatches.Apply(
                    existing,
                    operations),
                _ => null,
            };
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            return Error(HttpStatusCode.UnprocessableEntity, "Invalid", exception.Message);
        }

        if (patched is not JsonObject candidate)
            return Error(
                HttpStatusCode.UnsupportedMediaType,
                "UnsupportedMediaType",
                $"the fake does not support patch content type '{request.ContentType}'");
        var metadata = Metadata(candidate);
        if (Precondition(existing, metadata["uid"]?.GetValue<string>(), metadata["resourceVersion"]?.GetValue<string>())
            is { } conflict)
            return conflict;
        return Ok(HttpStatusCode.OK, Commit(route.Type, key, existing, candidate, scope) ?? existing);
    }

    private FakeKubernetesResponse Delete(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        var key = Key(route);
        if (!_objects.TryGetValue(key, out var existing))
            return NotFound(route);
        var options = request.Json as JsonObject;
        var preconditions = options?["preconditions"];
        if (Precondition(
                existing,
                preconditions?["uid"]?.GetValue<string>(),
                preconditions?["resourceVersion"]?.GetValue<string>()) is { } conflict)
            return conflict;
        var result = RequestDeletion(route.Type, key, existing);
        // A pending deletion returns the object; an immediate one returns a Status unless the type
        // reports the deleted object, as the API server's REST storage does per resource.
        if (_objects.ContainsKey(key) || route.Type.ReturnsDeletedObject)
            return Ok(HttpStatusCode.OK, result);
        var success = new JsonObject
        {
            ["kind"] = "Status",
            ["apiVersion"] = "v1",
            ["metadata"] = new JsonObject(),
            ["status"] = "Success",
            ["details"] = new JsonObject
            {
                ["name"] = route.Name,
                ["group"] = route.Type.Group,
                ["kind"] = route.Type.Plural,
                ["uid"] = result["metadata"]?["uid"]?.DeepClone(),
            },
        };
        return new FakeKubernetesResponse(HttpStatusCode.OK, Json, success.ToJsonString(), null);
    }

    private FakeKubernetesResponse DeleteCollection(FakeKubernetesRoute route, FakeKubernetesRequest request)
    {
        var labels = FakeKubernetesSelectors.Labels(request.QueryValue("labelSelector"));
        var fields = FakeKubernetesSelectors.Fields(request.QueryValue("fieldSelector"), route.Type);
        var deleted = new JsonArray();
        foreach (var (key, item) in _objects.Where(entry =>
                         entry.Key.ApiVersion == route.Type.ApiVersion && entry.Key.Plural == route.Type.Plural &&
                         (route.Namespace is null || entry.Key.Namespace == route.Namespace) && labels(entry.Value) &&
                         fields(entry.Value))
                     .ToArray())
            deleted.Add(RequestDeletion(route.Type, key, item).DeepClone());
        var list = new JsonObject
        {
            ["apiVersion"] = route.Type.ApiVersion,
            ["kind"] = route.Type.Kind + "List",
            ["metadata"] = new JsonObject { ["resourceVersion"] = Version(_resourceVersion) },
            ["items"] = deleted,
        };
        return new FakeKubernetesResponse(HttpStatusCode.OK, Json, list.ToJsonString(), null);
    }

    /// <summary>Deletes immediately unless finalizers, or namespace termination, keep the object.</summary>
    private JsonObject RequestDeletion(
        FakeKubernetesResourceType type,
        ObjectKey key,
        JsonObject existing)
    {
        if (existing["metadata"]?["deletionTimestamp"] is not null)
            return existing;
        var finalizers = existing["metadata"]?["finalizers"] as JsonArray;
        if (type.Plural != "namespaces" && finalizers is not { Count: > 0 })
        {
            Remove(type, key, existing);
            return existing;
        }

        var terminating = (JsonObject)existing.DeepClone();
        Metadata(terminating)["deletionTimestamp"] = Timestamp();
        if (type.Plural == "namespaces")
            terminating["status"] = new JsonObject { ["phase"] = "Terminating" };
        return Store(type, key, terminating, existing);
    }

    /// <summary>
    /// Stores an accepted write while keeping server-owned metadata. Returns the stored object, the
    /// unchanged object for a no-op write, or <see langword="null"/> when the write removed the last
    /// finalizer of a deleted object.
    /// </summary>
    private JsonObject? Commit(
        FakeKubernetesResourceType type,
        ObjectKey key,
        JsonObject existing,
        JsonObject candidate,
        CommitScope scope)
    {
        JsonObject next;
        if (scope == CommitScope.Status)
        {
            next = (JsonObject)existing.DeepClone();
            next["status"] = candidate["status"]?.DeepClone();
        }
        else
        {
            next = (JsonObject)candidate.DeepClone();
            if (scope == CommitScope.Main && type.HasStatus)
                next["status"] = existing["status"]?.DeepClone();
            if (scope == CommitScope.Main && type is { BuiltIn: true, Plural: "services" })
                KeepAllocatedAddresses(existing, next);
        }

        if (next["status"] is null)
            next.Remove("status");
        next["apiVersion"] = type.ApiVersion;
        next["kind"] = type.Kind;
        var metadata = Metadata(next);
        var current = Metadata(existing);
        foreach (var owned in new[]
                 {
                     "name", "namespace", "uid", "creationTimestamp", "deletionTimestamp", "resourceVersion",
                     "generation",
                 })
        {
            if (current[owned] is { } value)
                metadata[owned] = value.DeepClone();
            else
                metadata.Remove(owned);
        }

        if (JsonNode.DeepEquals(next, existing))
            return existing;
        if (current["generation"] is { } generation && SpecChanged(existing, next))
            metadata["generation"] = long.Parse(generation.ToJsonString(), CultureInfo.InvariantCulture) + 1;
        if (current["deletionTimestamp"] is not null && metadata["finalizers"] is not JsonArray { Count: > 0 })
        {
            Remove(type, key, next);
            return null;
        }

        return Store(type, key, next, existing);
    }

    private JsonObject Store(
        FakeKubernetesResourceType type,
        ObjectKey key,
        JsonObject item,
        JsonObject? previous)
    {
        Metadata(item)["resourceVersion"] = Version(++_resourceVersion);
        _objects[key] = item;
        Publish(type, previous is null ? "ADDED" : "MODIFIED", item, previous);
        return item;
    }

    private void Remove(
        FakeKubernetesResourceType type,
        ObjectKey key,
        JsonObject item)
    {
        _objects.Remove(key);
        if (type is { BuiltIn: true, Plural: "pods" })
            foreach (var log in _followedLogs.Where(log => log.Namespace == key.Namespace && log.Pod == key.Name))
                log.End();
        var deleted = (JsonObject)item.DeepClone();
        Metadata(deleted)["resourceVersion"] = Version(++_resourceVersion);
        Publish(type, "DELETED", deleted, null);
    }

    private void Publish(
        FakeKubernetesResourceType type,
        string eventType,
        JsonObject current,
        JsonObject? previous)
    {
        var stored = new StoredEvent(
            _resourceVersion,
            type,
            eventType,
            (JsonObject)current.DeepClone(),
            previous?.DeepClone() as JsonObject);
        _events.Add(stored);
        foreach (var watch in _watches.Where(watch => watch.Type == type))
            watch.Publish(eventType, stored.Current, stored.Previous);
    }

    /// <summary>The API server defaults that production code observes.</summary>
    private void ApplyDefaults(FakeKubernetesResourceType type, JsonObject item)
    {
        if (type is { BuiltIn: true, Plural: "secrets" })
            item["type"] ??= "Opaque";
        if (type is { BuiltIn: true, Plural: "services" } && item["spec"] is JsonObject spec)
        {
            spec["type"] ??= "ClusterIP";
            if (spec["type"]?.GetValue<string>() == "ExternalName" ||
                spec["clusterIP"]?.GetValue<string>() is { Length: > 0 })
                return;
            var address = $"10.43.{_allocatedAddresses / 250}.{_allocatedAddresses % 250 + 1}";
            _allocatedAddresses++;
            spec["clusterIP"] = address;
            spec["clusterIPs"] = new JsonArray(address);
        }
    }

    /// <summary>
    /// An update that leaves the cluster IP empty keeps the allocated one, as the API server's service
    /// storage does.
    /// </summary>
    private static void KeepAllocatedAddresses(JsonObject existing, JsonObject next)
    {
        if (existing["spec"] is not JsonObject current || next["spec"] is not JsonObject spec)
            return;
        if (spec["clusterIP"]?.GetValue<string>() is not { Length: > 0 } && current["clusterIP"] is { } address)
        {
            spec["clusterIP"] = address.DeepClone();
            spec["clusterIPs"] = current["clusterIPs"]?.DeepClone();
        }
    }

    private bool Terminating(string ns) =>
        _objects.TryGetValue(new ObjectKey("v1", "namespaces", "", ns), out var item) &&
        item["metadata"]?["deletionTimestamp"] is not null;

    private static FakeKubernetesResponse? Precondition(
        JsonObject existing,
        string? uid,
        string? resourceVersion)
    {
        var metadata = Metadata(existing);
        var currentUid = metadata["uid"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(uid) && uid != currentUid)
            return Error(
                HttpStatusCode.Conflict,
                "Conflict",
                $"Precondition failed: UID in precondition: {uid}, UID in object meta: {currentUid}");
        var currentVersion = metadata["resourceVersion"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(resourceVersion) && resourceVersion != currentVersion)
            return Error(
                HttpStatusCode.Conflict,
                "Conflict",
                "the object has been modified; please apply your changes to the latest version and try again");
        return null;
    }

    private static bool SpecChanged(JsonObject existing, JsonObject next)
    {
        static JsonObject Spec(JsonObject item)
        {
            var copy = (JsonObject)item.DeepClone();
            foreach (var field in new[] { "metadata", "status", "kind", "apiVersion" })
                copy.Remove(field);
            return copy;
        }

        return !JsonNode.DeepEquals(Spec(existing), Spec(next));
    }

    private static FakeKubernetesResponse? TypeMismatch(FakeKubernetesResourceType type, JsonObject candidate)
    {
        var apiVersion = candidate["apiVersion"]?.GetValue<string>();
        var kind = candidate["kind"]?.GetValue<string>();
        return (apiVersion is null || apiVersion == type.ApiVersion) && (kind is null || kind == type.Kind)
            ? null
            : Error(HttpStatusCode.BadRequest, "BadRequest", $"{apiVersion} {kind} does not match {type.Plural}");
    }

    private static JsonObject? ParseObject(FakeKubernetesRequest request)
    {
        try
        {
            return request.Json as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject Metadata(JsonObject item)
    {
        if (item["metadata"] is JsonObject metadata)
            return metadata;
        metadata = new JsonObject();
        item["metadata"] = metadata;
        return metadata;
    }

    private static ObjectKey Key(FakeKubernetesRoute route) => Key(route.Type, route.Namespace, route.Name);

    private static ObjectKey Key(
        FakeKubernetesResourceType type,
        string? ns,
        string? name) => new(
        type.ApiVersion,
        type.Plural,
        type.Namespaced ? ns ?? throw new InvalidOperationException($"{type.Kind} needs a namespace.") : "",
        name ?? throw new InvalidOperationException($"{type.Kind} needs a name."));

    private static FakeKubernetesResponse NotFound(FakeKubernetesRoute route) => Error(
        HttpStatusCode.NotFound,
        "NotFound",
        $"{route.Type.Plural} \"{route.Name}\" not found",
        route.Type,
        route.Name);

    private static FakeKubernetesResponse Ok(HttpStatusCode status, JsonObject item) =>
        new(status, Json, item.ToJsonString(), null);

    private static FakeKubernetesResponse Error(
        HttpStatusCode status,
        string reason,
        string message,
        FakeKubernetesResourceType? type = null,
        string? name = null) => new(status, Json, Status(status, reason, message, type, name).ToJsonString(), null);

    private static JsonObject Status(
        HttpStatusCode status,
        string reason,
        string message,
        FakeKubernetesResourceType? type = null,
        string? name = null) => new()
    {
        ["kind"] = "Status",
        ["apiVersion"] = "v1",
        ["metadata"] = new JsonObject(),
        ["status"] = "Failure",
        ["message"] = message,
        ["reason"] = reason,
        ["details"] = type is null
            ? null
            : new JsonObject { ["name"] = name, ["group"] = type.Group, ["kind"] = type.Plural },
        ["code"] = (int)status,
    };

    private static string Version(long version) => version.ToString(CultureInfo.InvariantCulture);

    private enum CommitScope
    {
        /// <summary>A write to the main resource: the stored status is kept.</summary>
        Main,

        /// <summary>A write to the status subresource: only the status changes.</summary>
        Status,

        /// <summary>A controller acting through <see cref="Modify{T}"/>: everything but server-owned metadata.</summary>
        Everything,
    }

    private readonly record struct ObjectKey(
        string ApiVersion,
        string Plural,
        string Namespace,
        string Name
    );

    private sealed record StoredEvent(
        long Version,
        FakeKubernetesResourceType Type,
        string EventType,
        JsonObject Current,
        JsonObject? Previous
    );
}
