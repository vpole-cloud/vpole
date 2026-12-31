// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>What a process of a web service can start with. REST and the manifest share these rules.</summary>
public static class WebServiceProcessRules
{
    public static string CommandMessage { get; } =
        $"Name a program first, then its arguments: up to {ProcessArguments.MaximumCount} in all, each with up to {ProcessArguments.MaximumLength} characters.";

    public static string ArgumentsMessage { get; } =
        $"Give 1 to {ProcessArguments.MaximumCount} arguments, each with up to {ProcessArguments.MaximumLength} characters, or leave them out.";

    /// <summary>Also accepts null, which keeps the user of the image. Kubernetes has no user above the largest int.</summary>
    public static bool IsNonRootUser(int? userId) => userId is null or > 0;
}

public sealed class WebServiceProbeSpecValidator : AbstractValidator<ProbeSpecDto>
{
    public WebServiceProbeSpecValidator()
    {
        RuleFor(probes => probes.Startup!).SetValidator(new WebServiceProbeConfigValidator());
        RuleFor(probes => probes.Liveness!).SetValidator(new WebServiceProbeConfigValidator());
        RuleFor(probes => probes.Readiness!).SetValidator(new WebServiceProbeConfigValidator());
        // Kubernetes accepts no other value for these two.
        RuleFor(probes => probes.Startup!.SuccessThreshold).Equal(1).When(probes => probes.Startup is not null);
        RuleFor(probes => probes.Liveness!.SuccessThreshold).Equal(1).When(probes => probes.Liveness is not null);
    }
}

public sealed class WebServiceProbeConfigValidator : AbstractValidator<ProbeConfigDto>
{
    private const int MaximumPathLength = 200;

    // The names of container ports are internal and can change, so a probe takes only a number.
    private const string PortMessage = "Use a port number from 1 to 65535.";

    public WebServiceProbeConfigValidator()
    {
        RuleFor(probe => probe)
            .Must(probe => new object?[] { probe.Http, probe.Tcp, probe.Command }.Count(kind => kind is not null) == 1)
            .WithMessage("Use exactly one of http, tcp and command.");
        When(
            probe => probe.Http is not null,
            () =>
            {
                RuleFor(probe => probe.Http!.Path)
                    .Must(path => path is { Length: <= MaximumPathLength } && path.StartsWith('/'))
                    .WithMessage($"Use a path that starts with /, up to {MaximumPathLength} characters.");
                RuleFor(probe => probe.Http!.Port).Must(IsPort).WithMessage(PortMessage);
            });
        When(
            probe => probe.Tcp is not null,
            () => RuleFor(probe => probe.Tcp!.Port).Must(IsPort).WithMessage(PortMessage));
        RuleFor(probe => probe.Command)
            .Must(ProcessArguments.IsValidCommand)
            .WithMessage(WebServiceProcessRules.CommandMessage)
            .When(probe => probe.Command is not null);
        RuleFor(probe => probe.InitialDelaySeconds).InclusiveBetween(0, 300);
        RuleFor(probe => probe.PeriodSeconds).InclusiveBetween(1, 120);
        RuleFor(probe => probe.TimeoutSeconds).InclusiveBetween(1, 60);
        RuleFor(probe => probe.FailureThreshold).InclusiveBetween(1, 10);
        RuleFor(probe => probe.SuccessThreshold).InclusiveBetween(1, 10);
    }

    private static bool IsPort(string? port) => NetworkPort.TryParse(port, out _) && !port!.StartsWith('0');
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
