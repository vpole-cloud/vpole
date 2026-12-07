// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pole.Testing.Kubernetes;

/// <summary>Label and field selectors as the API server evaluates them.</summary>
/// <remarks>
/// Field selectors accept only the fields the API server supports for the resource; others are
/// rejected with <see cref="NotSupportedException"/>, which the API answers with 400.
/// </remarks>
internal static class FakeKubernetesSelectors
{
    private static readonly Dictionary<string, string[]> SupportedFields = new(StringComparer.Ordinal)
    {
        ["pods"] =
        [
            "spec.nodeName", "spec.restartPolicy", "spec.schedulerName", "spec.serviceAccountName",
            "spec.hostNetwork", "status.phase", "status.podIP", "status.nominatedNodeName",
        ],
        ["events"] =
        [
            "involvedObject.kind", "involvedObject.namespace", "involvedObject.name", "involvedObject.uid",
            "involvedObject.apiVersion", "involvedObject.resourceVersion", "involvedObject.fieldPath", "reason",
            "reportingComponent", "source", "type",
        ],
        ["secrets"] = ["type"],
        ["namespaces"] = ["status.phase"],
        ["nodes"] = ["spec.unschedulable"],
        ["replicasets"] = ["status.replicas"],
        ["jobs"] = ["status.successful"],
    };

    public static Func<JsonObject, bool> Labels(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return _ => true;
        var requirements = SplitRequirements(selector).Select(ParseLabelRequirement).ToArray();
        return item =>
        {
            var labels = item["metadata"]?["labels"] as JsonObject;
            return requirements.All(requirement => requirement(labels));
        };
    }

    public static Func<JsonObject, bool> Fields(string? selector, FakeKubernetesResourceType type)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return _ => true;
        var requirements = selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(requirement => ParseFieldRequirement(requirement, type))
            .ToArray();
        return item => requirements.All(requirement => requirement(item));
    }

    private static Func<JsonObject?, bool> ParseLabelRequirement(string raw)
    {
        var requirement = raw.Trim();
        foreach (var (word, include) in new[] { (" notin ", false), (" in ", true) })
        {
            var index = requirement.IndexOf(word, StringComparison.Ordinal);
            if (index < 0)
                continue;
            var key = requirement[..index].Trim();
            var set = requirement[(index + word.Length)..].Trim();
            if (!set.StartsWith('(') || !set.EndsWith(')'))
                throw new FormatException($"Invalid label selector requirement '{raw}'.");
            var values = set[1..^1].Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            return labels =>
            {
                var value = Label(labels, key);
                return include
                    ? value is not null && values.Contains(value)
                    : value is null || !values.Contains(value);
            };
        }

        if (requirement.StartsWith('!'))
        {
            var key = requirement[1..].Trim();
            return labels => Label(labels, key) is null;
        }

        var notEqual = requirement.IndexOf("!=", StringComparison.Ordinal);
        if (notEqual >= 0)
        {
            var key = requirement[..notEqual].Trim();
            var value = requirement[(notEqual + 2)..].Trim();
            return labels => Label(labels, key) != value;
        }

        var equal = requirement.IndexOf('=');
        if (equal >= 0)
        {
            var key = requirement[..equal].Trim();
            var value = requirement[(equal + 1)..].TrimStart('=').Trim();
            return labels => Label(labels, key) == value;
        }

        return labels => Label(labels, requirement) is not null;
    }

    private static Func<JsonObject, bool> ParseFieldRequirement(string requirement, FakeKubernetesResourceType type)
    {
        var notEqual = requirement.IndexOf("!=", StringComparison.Ordinal);
        var equal = requirement.IndexOf('=');
        if (equal < 0)
            throw new FormatException($"Invalid field selector requirement '{requirement}'.");
        var (path, value) = notEqual >= 0
            ? (requirement[..notEqual].Trim(), requirement[(notEqual + 2)..].Trim())
            : (requirement[..equal].Trim(), requirement[(equal + 1)..].TrimStart('=').Trim());
        var supported = path is "metadata.name" or "metadata.namespace" ||
            (type.BuiltIn && SupportedFields.TryGetValue(type.Plural, out var fields) && fields.Contains(path));
        if (!supported)
            throw new NotSupportedException($"field label not supported: {path}");
        return notEqual >= 0 ? item => Field(item, path) != value : item => Field(item, path) == value;
    }

    private static string? Label(JsonObject? labels, string key) =>
        labels?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Field(JsonObject item, string path)
    {
        JsonNode? current = item;
        foreach (var segment in path.Split('.'))
            current = current is JsonObject parent ? parent[segment] : null;
        return current switch
        {
            null => "",
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            _ => current.ToJsonString(),
        };
    }

    private static IEnumerable<string> SplitRequirements(string selector)
    {
        var depth = 0;
        var start = 0;
        for (var index = 0; index < selector.Length; index++)
        {
            switch (selector[index])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    yield return selector[start..index];
                    start = index + 1;
                    break;
            }
        }

        if (start < selector.Length)
            yield return selector[start..];
    }
}
