// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Linq.Expressions;
using FluentValidation;

namespace Pole.Validation;

public static class PageValidationExtensions
{
    public const int DefaultMaximumPageSize = 200;

    /// <summary>
    ///     Requires a 1-based page number, a page size from 1 to <paramref name="maximumPageSize" /> and an offset
    ///     that fits a 32-bit integer.
    /// </summary>
    public static void ValidatePage<T>(
        this AbstractValidator<T> validator,
        Expression<Func<T, int>> pageNumber,
        Expression<Func<T, int>> pageSize,
        int maximumPageSize = DefaultMaximumPageSize)
    {
        var readPageSize = pageSize.Compile();
        validator.RuleFor(pageSize).InclusiveBetween(1, maximumPageSize);
        validator.RuleFor(pageNumber)
            .GreaterThan(0)
            .Must((request, number) => (number - 1L) * readPageSize(request) <= int.MaxValue)
            .WithMessage("The requested page offset is too large.");
    }
}
