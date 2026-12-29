// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Commands;

public sealed class WebServiceProbeSpecValidator : AbstractValidator<ProbeSpecDto>
{
    public WebServiceProbeSpecValidator()
    {
        RuleFor(probes => probes.Startup).NotNull().SetValidator(new WebServiceProbeConfigValidator());
        RuleFor(probes => probes.Liveness).NotNull().SetValidator(new WebServiceProbeConfigValidator());
        RuleFor(probes => probes.Readiness).NotNull().SetValidator(new WebServiceProbeConfigValidator());
    }
}

public sealed class WebServiceProbeConfigValidator : AbstractValidator<ProbeConfigDto>
{
    public WebServiceProbeConfigValidator()
    {
        RuleFor(probe => probe.Path).NotEmpty().MaximumLength(200);
        RuleFor(probe => probe.Port).NotEmpty().MaximumLength(10);
        RuleFor(probe => probe.InitialDelaySeconds).InclusiveBetween(0, 300);
        RuleFor(probe => probe.PeriodSeconds).InclusiveBetween(1, 120);
        RuleFor(probe => probe.TimeoutSeconds).InclusiveBetween(1, 60);
        RuleFor(probe => probe.FailureThreshold).InclusiveBetween(1, 10);
        RuleFor(probe => probe.SuccessThreshold).InclusiveBetween(1, 10);
    }
}

public sealed class WebServiceMetricsValidator : AbstractValidator<WebServiceMetricsDto>
{
    public WebServiceMetricsValidator()
    {
        RuleFor(metrics => metrics.Port).InclusiveBetween(1, 65535);
        RuleFor(metrics => metrics.Path)
            .Must(WebServiceMetrics.IsValidPath)
            .WithMessage(
                $"Use a URL path that starts with / and has no query, up to {WebServiceMetrics.MaximumPathLength} characters.");
    }
}

public sealed class WebServicePortMappingValidator : AbstractValidator<PortMappingDto>
{
    public WebServicePortMappingValidator()
    {
        RuleFor(mapping => mapping.ServicePort).InclusiveBetween(1, 65535);
        RuleFor(mapping => mapping.TargetPort).NotEmpty().MaximumLength(10);
        RuleFor(mapping => mapping.Protocol)
            .Must(protocol => protocol is "TCP" or "UDP" or "SCTP")
            .WithMessage("Use a supported port protocol: TCP, UDP or SCTP.");
        RuleFor(mapping => mapping.Name).NotNull();
    }
}
