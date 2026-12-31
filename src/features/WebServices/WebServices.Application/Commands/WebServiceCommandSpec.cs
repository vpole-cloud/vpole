// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentValidation;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Commands;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceImageReference(
    string Server,
    string Name,
    string Tag
);

/// <summary>One key of a Secret, given by the Secret's name.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceSecretKey(
    string Secret,
    string Key
);

/// <param name="Connection">
///     Null keeps the connection that this variable already uses in the same way. A caller sends it when the read hid the
///     name from them.
/// </param>
/// <param name="ValueKind">Which value of the connection the variable gets.</param>
/// <param name="ConfigurationKey">The key, when the value is a configuration of the destination.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceConnectionValue(
    string? Connection,
    string ValueKind,
    string? ConfigurationKey = null
);

/// <param name="ConnectionEnvironmentReferences">Null keeps the connections that the service uses.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceConfiguration(
    ImmutableDictionary<string, string> EnvironmentVariables,
    ImmutableList<PortMappingDto> PortMappings,
    ImmutableDictionary<string, WebServiceSecretKey> SecretEnvironmentReferences,
    ImmutableDictionary<string, WebServiceConnectionValue>? ConnectionEnvironmentReferences
);

/// <summary>What a web service runs. It holds names only; the command turns them into IDs.</summary>
/// <param name="Image">Null when the image comes from a build.</param>
/// <param name="Command">
///     The program and its first arguments, without a shell. It replaces the entrypoint of the image and drops the
///     arguments of the image. Null keeps both.
/// </param>
/// <param name="Args">Replaces the arguments of the image. Null keeps them, unless there is a command.</param>
/// <param name="UserId">Runs the application as this user instead of the one in the image. Root is not possible.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServiceCommandSpec(
    WebServiceImageReference? Image,
    WebServiceConfiguration Config,
    AutoscalingSpecDto? Autoscaling,
    ProbeSpecDto Probes,
    bool InternetAccess,
    WebServiceMetricsDto? Metrics,
    ImmutableList<string>? Command = null,
    ImmutableList<string>? Args = null,
    int? UserId = null
)
{
    internal WebServiceSpec ToDomain(
        WebServiceImage image,
        ImmutableDictionary<string, SecretEnvironmentReference> secrets,
        ImmutableDictionary<string, ConnectionEnvironmentReference> connections) => new(
        image,
        new WebServiceConfig
        {
            EnvironmentVariables = Config.EnvironmentVariables,
            PortMappings = Config.PortMappings
                .Select(port => new PortMapping(port.ServicePort, port.TargetPort, port.Protocol, port.Name))
                .ToImmutableList(),
            SecretEnvironmentReferences = secrets,
            ConnectionEnvironmentReferences = connections,
        },
        Autoscaling?.ToDomain(),
        Probes.ToDomain(),
        InternetAccess,
        Metrics?.ToDomain(),
        Command is null ? null : new ProcessArguments(Command),
        Args is null ? null : new ProcessArguments(Args),
        UserId);
}

/// <summary>The rules that hold for every caller. A manifest has some stricter ones, which its own reader checks.</summary>
public sealed partial class WebServiceCommandSpecValidator : AbstractValidator<WebServiceCommandSpec>
{
    public const int MaximumReferences = 64;
    private const int MaximumNameLength = 128;

    public WebServiceCommandSpecValidator()
    {
        When(
            spec => spec.Image is not null,
            () =>
            {
                RuleFor(spec => spec.Image!.Server).NotEmpty().MaximumLength(255);
                RuleFor(spec => spec.Image!.Name).NotEmpty().MaximumLength(255);
                RuleFor(spec => spec.Image!.Tag).NotEmpty().MaximumLength(100);
            });
        RuleFor(spec => spec.Probes).NotNull().SetValidator(new WebServiceProbeSpecValidator());
        RuleFor(spec => spec.Metrics!)
            .SetValidator(new WebServiceMetricsValidator())
            .When(spec => spec.Metrics is not null);
        RuleFor(spec => spec.Command)
            .Must(ProcessArguments.IsValidCommand)
            .WithMessage(WebServiceProcessRules.CommandMessage)
            .When(spec => spec.Command is not null);
        RuleFor(spec => spec.Args)
            .Must(ProcessArguments.AreValid)
            .WithMessage(WebServiceProcessRules.ArgumentsMessage)
            .When(spec => spec.Args is not null);
        RuleFor(spec => spec.UserId)
            .Must(WebServiceProcessRules.IsNonRootUser)
            .WithMessage("Use a user ID above 0. An application cannot run as root.");
        RuleFor(spec => spec.Autoscaling)
            .Must(WebServiceAutoscalingRules.IsValid)
            .WithMessage(WebServiceAutoscalingRules.Message)
            .When(spec => spec.Autoscaling is not null);
        RuleFor(spec => spec.Config).NotNull();
        When(
            spec => spec.Config is not null,
            () =>
            {
                RuleFor(spec => spec.Config.EnvironmentVariables).NotNull();
                RuleFor(spec => spec.Config.SecretEnvironmentReferences).NotNull();
                RuleFor(spec => spec.Config.PortMappings).NotNull();
                RuleForEach(spec => spec.Config.PortMappings)
                    .NotNull()
                    .SetValidator(new WebServicePortMappingValidator());
                RuleFor(spec => spec.Config)
                    .Must(ValidEnvironment)
                    .WithMessage("Use distinct environment names and valid connection or Secret references.");
            });
    }

    private static bool ValidEnvironment(WebServiceConfiguration config)
    {
        var secrets = config.SecretEnvironmentReferences;
        if (config.EnvironmentVariables is null || secrets is null ||
            config.EnvironmentVariables.Values.Any(value => value is null))
            return false;

        var connections = config.ConnectionEnvironmentReferences ??
            ImmutableDictionary<string, WebServiceConnectionValue>.Empty;
        var references = connections.Keys.Concat(secrets.Keys).ToArray();
        var names = references.Concat(config.EnvironmentVariables.Keys).ToArray();
        return references.Length <= MaximumReferences &&
            names.Distinct(StringComparer.Ordinal).Count() == names.Length &&
            references.All(name => name.Length <= MaximumNameLength && EnvironmentName().IsMatch(name)) &&
            connections.Values.All(ValidConnection) && secrets.Values.All(reference =>
                reference is not null && !string.IsNullOrWhiteSpace(reference.Secret) &&
                SecretKeyReferenceRules.ValidKey(reference.Key));
    }

    private static bool ValidConnection(WebServiceConnectionValue value) => value is not null &&
        value.Connection is null or { Length: > 0 } &&
        ((value.ValueKind is "Host" or "Port" && value.ConfigurationKey is null) ||
            (value.ValueKind == "Configuration" && value.ConfigurationKey is { Length: <= MaximumNameLength } key &&
                !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl)));

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentName();
}
