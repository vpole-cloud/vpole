// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.RedisServices.Domain;

/// <summary>The one rule for a tag of a Redis service: any text that is not blank.</summary>
public static class RedisTag
{
    public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value);
}
