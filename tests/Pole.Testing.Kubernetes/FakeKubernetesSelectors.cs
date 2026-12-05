// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pole.Testing.Kubernetes;

/// <summary>Label and field selectors as the API server evaluates them.</summary>
/// <remarks>
/// Field selectors accept any dotted path, while the real API server supports only a few fields
/// per resource. Contract tests against the lab keep production code on supported fields.
/// </remarks>
internal static class FakeKubernetesSelectors
{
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

    public static Func<JsonObject, bool> Fields(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return _ => true;
        var requirements = selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseFieldRequirement)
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

    private static Func<JsonObject, bool> ParseFieldRequirement(string requirement)
    {
        var notEqual = requirement.IndexOf("!=", StringComparison.Ordinal);
        if (notEqual >= 0)
        {
            var path = requirement[..notEqual].Trim();
            var value = requirement[(notEqual + 2)..].Trim();
            return item => Field(item, path) != value;
        }

        var equal = requirement.IndexOf('=');
        if (equal < 0)
            throw new FormatException($"Invalid field selector requirement '{requirement}'.");
        var fieldPath = requirement[..equal].Trim();
        var expected = requirement[(equal + 1)..].TrimStart('=').Trim();
        return item => Field(item, fieldPath) == expected;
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
