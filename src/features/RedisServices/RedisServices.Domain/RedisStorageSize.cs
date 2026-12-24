// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.RedisServices.Domain;

/// <summary>The one size limit of a Redis service's storage, in GiB.</summary>
public static class RedisStorageSize
{
    public const int MinimumGb = 1;
    public const int MaximumGb = 1000;

    public static bool IsValid(int sizeGb) => sizeGb is >= MinimumGb and <= MaximumGb;
}
