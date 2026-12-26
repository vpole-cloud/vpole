// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json.Nodes;

namespace Pole.Testing.Kubernetes;

/// <summary>JSON merge patch (RFC 7386) and JSON patch (RFC 6902) for <see cref="FakeKubernetesApi"/>.</summary>
internal static class FakeKubernetesPatches
{
    public static JsonNode? Merge(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject patchObject)
            return patch?.DeepClone();
        var result = target is JsonObject targetObject ? (JsonObject)targetObject.DeepClone() : new JsonObject();
        foreach (var (key, value) in patchObject)
        {
            if (value is null)
            {
                result.Remove(key);
                continue;
            }

            var merged = Merge(result[key], value);
            result[key] = merged;
        }

        return result;
    }

    /// <summary>Applies the operations; a failed <c>test</c> or an invalid path throws <see cref="InvalidOperationException"/>.</summary>
    public static JsonNode Apply(JsonNode target, JsonArray operations)
    {
        var document = target.DeepClone();
        foreach (var operation in operations.OfType<JsonObject>())
        {
            var op = operation["op"]?.GetValue<string>();
            var path = operation["path"]?.GetValue<string>() ??
                throw new InvalidOperationException("A JSON patch operation needs a path.");
            switch (op)
            {
                case "add":
                    document = Add(document, path, operation["value"]?.DeepClone());
                    break;
                case "replace":
                    Remove(document, path);
                    document = Add(document, path, operation["value"]?.DeepClone());
                    break;
                case "remove":
                    Remove(document, path);
                    break;
                case "test":
                    if (!JsonNode.DeepEquals(Find(document, path), operation["value"]))
                        throw new InvalidOperationException($"JSON patch test failed at '{path}'.");
                    break;
                default:
                    throw new InvalidOperationException($"JSON patch operation '{op}' is not supported.");
            }
        }

        return document;
    }

    private static JsonNode Add(
        JsonNode document,
        string path,
        JsonNode? value)
    {
        if (path.Length == 0)
            return value ?? throw new InvalidOperationException("The document root cannot be null.");
        var (parent, key) = Parent(document, path);
        switch (parent)
        {
            case JsonObject parentObject:
                parentObject[key] = value;
                break;
            case JsonArray array when key == "-":
                array.Add(value);
                break;
            case JsonArray array:
                var index = Index(key, array.Count);
                array.Insert(index, value);
                break;
            default:
                throw new InvalidOperationException($"JSON patch path '{path}' has no parent.");
        }

        return document;
    }

    private static void Remove(JsonNode document, string path)
    {
        var (parent, key) = Parent(document, path);
        switch (parent)
        {
            case JsonObject parentObject when parentObject.ContainsKey(key):
                parentObject.Remove(key);
                break;
            case JsonArray array:
                array.RemoveAt(Index(key, array.Count - 1));
                break;
            default:
                throw new InvalidOperationException($"JSON patch path '{path}' does not exist.");
        }
    }

    private static JsonNode? Find(JsonNode document, string path)
    {
        if (path.Length == 0)
            return document;
        var (parent, key) = Parent(document, path);
        return parent switch
        {
            JsonObject parentObject => parentObject[key],
            JsonArray array => array[Index(key, array.Count - 1)],
            _ => null,
        };
    }

    private static (JsonNode? Parent, string Key) Parent(JsonNode document, string path)
    {
        if (!path.StartsWith('/'))
            throw new InvalidOperationException($"JSON patch path '{path}' must start with '/'.");
        var segments = path[1..].Split('/').Select(segment => segment.Replace("~1", "/").Replace("~0", "~")).ToArray();
        JsonNode? current = document;
        foreach (var segment in segments[..^1])
        {
            current = current switch
            {
                JsonObject currentObject => currentObject[segment],
                JsonArray array => array[Index(segment, array.Count - 1)],
                _ => null,
            };
        }

        return (current, segments[^1]);
    }

    private static int Index(string segment, int maximum)
    {
        if (!int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index > maximum)
            throw new InvalidOperationException($"JSON patch array index '{segment}' is out of range.");
        return index;
    }
}
