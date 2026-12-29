// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Common;

public sealed class FunctionResourcesValidator : AbstractValidator<FunctionResources>
{
    public FunctionResourcesValidator()
    {
        RuleFor(resources => resources.Requests).NotNull().SetValidator(new FunctionResourceValuesValidator());
        RuleFor(resources => resources.Limits).NotNull().SetValidator(new FunctionResourceValuesValidator());
        RuleFor(resources => resources)
            .Must(resources => resources.Requests is not null && resources.Limits is not null &&
                resources.Limits.CpuMillis >= resources.Requests.CpuMillis &&
                resources.Limits.MemoryMi >= resources.Requests.MemoryMi)
            .WithMessage("Resource limits cannot be lower than requests.");
    }
}

public sealed class FunctionResourceValuesValidator : AbstractValidator<FunctionResourceValues>
{
    public FunctionResourceValuesValidator()
    {
        RuleFor(resources => resources.CpuMillis).GreaterThan(0);
        RuleFor(resources => resources.MemoryMi).GreaterThan(0);
    }
}

public sealed class FunctionScalingPolicyValidator : AbstractValidator<FunctionScalingPolicy>
{
    public FunctionScalingPolicyValidator()
    {
        RuleFor(scaling => scaling.MinInstances).GreaterThanOrEqualTo(0);
        RuleFor(scaling => scaling.MaxInstances).GreaterThan(0);
        RuleFor(scaling => scaling)
            .Must(value => value.MinInstances <= value.MaxInstances)
            .WithMessage("MinInstances cannot exceed MaxInstances.");
        RuleFor(scaling => scaling.TargetConcurrencyPerInstance).GreaterThan(0);
        RuleFor(scaling => scaling.MaxConcurrencyPerInstance).GreaterThan(0);
        RuleFor(scaling => scaling.ScaleDownDelaySeconds).InclusiveBetween(0, 3600);
        RuleFor(scaling => scaling.ActivationTimeoutSeconds)
            .InclusiveBetween(
                FunctionScalingPolicy.MinimumActivationTimeoutSeconds,
                FunctionScalingPolicy.MaximumActivationTimeoutSeconds);
        RuleFor(scaling => scaling)
            .Must(value => value.TargetConcurrencyPerInstance <= value.MaxConcurrencyPerInstance)
            .WithMessage("Target concurrency cannot exceed maximum concurrency.");
    }
}
