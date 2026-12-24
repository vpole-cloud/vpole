// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;

namespace Pole.Features.SeaweedFS.Application.Commands;

internal static class SeaweedFSCommandRules
{
    public static void SeaweedFSTags<T>(this IRuleBuilderInitial<T, ImmutableHashSet<string>> tags) => tags
        .NotNull()
        .ForEach(tag => tag.NotEmpty().MaximumLength(30));
}
