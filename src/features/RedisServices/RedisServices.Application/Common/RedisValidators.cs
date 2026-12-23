// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Features.RedisServices.Domain;
using Pole.Validation;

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

public sealed class RedisSpecDtoValidator : AbstractValidator<RedisSpecDto>
{
    public RedisSpecDtoValidator()
    {
        RuleFor(x => x.Storage).SetValidator(new StorageDtoValidator());
    }
}

public sealed class StorageDtoValidator : AbstractValidator<StorageDto>
{
    public StorageDtoValidator()
    {
        RuleFor(x => x.SizeGb).RedisStorageSize();
        RuleFor(x => x.StorageProfileId).NotEmpty().MaximumLength(100).MongoObjectId("Storage profile ID");
    }
}
