// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Core.Multitenancy;

/// <summary>One revision of one resource. The ID tells it from another resource that later gets the same name.</summary>
public sealed record ResourceVersion(
    string Id,
    long Revision
);
