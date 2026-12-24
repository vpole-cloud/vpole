// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Common;

internal static class RedisValidationRules
{
    public static IRuleBuilderOptions<T, int> RedisStorageSize<T>(this IRuleBuilder<T, int> rule) =>
        rule.InclusiveBetween(Domain.RedisStorageSize.MinimumGb, Domain.RedisStorageSize.MaximumGb);

    public static IRuleBuilderOptions<T, ImmutableHashSet<string>> RedisTags<T>(
        this IRuleBuilder<T, ImmutableHashSet<string>> rule) => rule
        .NotNull()
        .Must(tags => tags is null || tags.All(RedisTag.IsValid))
        .WithMessage("Tags must not be blank.");
}
