// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceGroups.Contracts;

/// <summary>
///     The beginning of the names of all runtime cell namespaces, followed by "-t-". The setting can differ from it in case
///     and length.
/// </summary>
public delegate string GetRuntimeCellNamespacePrefix();
