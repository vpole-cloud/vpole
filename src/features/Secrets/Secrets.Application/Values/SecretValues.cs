// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.Secrets.Application.Values;

/// <summary>
///     The plain values of a Secret between a user's request and their encryption. It is the only type that carries them:
///     it prints as redacted, cannot be serialized, and only <see cref="EncryptSecretVersion" /> reveals it. No outcome,
///     event, audit record or Git plan may contain it.
/// </summary>
[JsonConverter(typeof(RefusingConverter))]
public sealed class SecretValues(
    IReadOnlyDictionary<string, string> values
)
{
    public const int MaximumTotalBytes = 64 * 1024;

    private readonly ImmutableDictionary<string, string> _values = values.ToImmutableDictionary(StringComparer.Ordinal);

    public IEnumerable<string> Keys => _values.Keys;

    /// <summary>Whether the values can be stored. The answer says nothing about a value.</summary>
    public bool AreValid =>
        _values is { Count: > 0 and <= SecretKeyReferenceRules.MaximumKeys } &&
        _values.All(pair => SecretKeyReferenceRules.ValidKey(pair.Key) && pair.Value is not null) &&
        _values.Sum(pair => (long)Encoding.UTF8.GetByteCount(pair.Value)) <= MaximumTotalBytes;

    internal IReadOnlyDictionary<string, string> Reveal() => _values;

    public override string ToString() => "SecretValues([REDACTED])";

    private sealed class RefusingConverter : JsonConverter<SecretValues>
    {
        public override SecretValues Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options) => throw Refused();

        public override void Write(
            Utf8JsonWriter writer,
            SecretValues value,
            JsonSerializerOptions options) => throw Refused();

        private static NotSupportedException Refused() => new("Secret values cannot be serialized.");
    }
}
