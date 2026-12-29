// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using FluentValidation;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Functions.Protocol;
using Pole.Workloads;

namespace Pole.Features.Functions.Application.Commands;

/// <summary>One key of a Secret, given by the Secret's name.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionSecretKey(
    string Secret,
    string Key
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionAppConfiguration(
    ImmutableDictionary<string, string> EnvironmentVariables,
    ImmutableDictionary<string, FunctionSecretKey> SecretReferences
);

/// <summary>What a Function App runs. It holds names only; the command turns them into IDs.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionAppSpec(
    FunctionImageRequest Image,
    FunctionAppConfiguration Configuration,
    FunctionResources Resources,
    FunctionScalingPolicy Scaling,
    ImmutableList<FunctionHandlerRequest> Handlers,
    bool InternetAccess = false
)
{
    /// <param name="secretIds">The ID of every Secret that the spec names.</param>
    /// <param name="handlersOf">The revision whose triggers and schedules go on.</param>
    /// <param name="currentImage">The image of the newest revision. The same image keeps its digest.</param>
    internal FunctionRevisionSpec ToRevisionSpec(
        IReadOnlyDictionary<string, string> secretIds,
        FunctionRevision? handlersOf,
        FunctionImage? currentImage)
    {
        var known = currentImage is not null && currentImage.Server == Image.Server &&
            currentImage.Name == Image.Name && currentImage.Tag == Image.Tag;
        return new FunctionRevisionSpec(
            new FunctionImage(
                Image.Server,
                Image.Name,
                Image.Tag,
                known ? currentImage!.Digest : null,
                currentImage?.PullSecretName),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                Configuration.EnvironmentVariables,
                Configuration.SecretReferences.ToImmutableDictionary(
                    entry => entry.Key,
                    entry => new FunctionSecretReference(secretIds[entry.Value.Secret], entry.Value.Key),
                    StringComparer.Ordinal)),
            Resources,
            Scaling,
            FunctionTriggerReconciler.Reconcile(handlersOf?.Spec.Handlers ?? [], Handlers.ToDomain()),
            InternetAccess);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionImageRequest(
    string Server,
    string Name,
    string Tag
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FunctionHandlerRequest(
    string Name,
    int MaxConcurrencyPerInstance,
    FunctionTriggerRequest Trigger
);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HttpFunctionTriggerRequest), "http")]
[JsonDerivedType(typeof(TimerFunctionTriggerRequest), "timer")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public closed record FunctionTriggerRequest;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HttpFunctionTriggerRequest(
    string Route,
    ImmutableHashSet<string> Methods,
    FunctionExposure Exposure
) : FunctionTriggerRequest;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TimerFunctionTriggerRequest(
    string Cron,
    TimerConcurrencyPolicy ConcurrencyPolicy,
    TimerMisfirePolicy MisfirePolicy,
    FunctionRetryPolicy Retry
) : FunctionTriggerRequest;

internal static class FunctionSpecValues
{
    public static ImmutableList<FunctionHandlerSpec> ToDomain(this ImmutableList<FunctionHandlerRequest> handlers) =>
        handlers.Select(handler => new FunctionHandlerSpec(
                handler.Name,
                handler.MaxConcurrencyPerInstance,
                handler.Trigger switch
                {
                    HttpFunctionTriggerRequest http => new HttpFunctionTriggerSpec(
                        TriggerId: "",
                        http.Route,
                        http.Methods
                            .Select(method => method.ToUpperInvariant())
                            .ToImmutableHashSet(StringComparer.Ordinal),
                        http.Exposure),
                    TimerFunctionTriggerRequest timer => new TimerFunctionTriggerSpec(
                        TriggerId: "",
                        timer.Cron,
                        "UTC",
                        timer.ConcurrencyPolicy,
                        timer.MisfirePolicy,
                        ScheduleVersion: 1,
                        timer.Retry),
                }))
            .ToImmutableList();
}

public sealed class FunctionAppSpecValidator : AbstractValidator<FunctionAppSpec>
{
    public FunctionAppSpecValidator()
    {
        RuleFor(spec => spec.Configuration).NotNull().SetValidator(new FunctionAppConfigurationValidator());
        RuleFor(spec => spec.Image).NotNull().SetValidator(new FunctionImageRequestValidator());
        RuleFor(spec => spec.Resources).NotNull().SetValidator(new FunctionResourcesValidator());
        RuleFor(spec => spec.Scaling).NotNull().SetValidator(new FunctionScalingPolicyValidator());
        RuleFor(spec => spec.Handlers).NotNull().NotEmpty();
        When(
            spec => spec.Handlers is not null,
            () =>
            {
                RuleFor(spec => spec.Handlers)
                    .Must(handlers =>
                        handlers.Select(handler => handler?.Name).Distinct(StringComparer.Ordinal).Count() ==
                        handlers.Count)
                    .WithMessage("Handler names must be unique.");
                RuleForEach(spec => spec.Handlers).NotNull().SetValidator(new FunctionHandlerSpecValidator());
                RuleFor(spec => spec.Handlers)
                    .Must(HaveNoOverlappingHttpRoutes)
                    .WithMessage("HTTP handler routes and methods must not overlap.");
            });
        When(
            spec => spec.Handlers is not null && spec.Scaling is not null,
            () =>
            {
                RuleFor(spec => spec)
                    .Must(spec => spec.Handlers.All(handler => handler is not null &&
                        handler.MaxConcurrencyPerInstance <= spec.Scaling.MaxConcurrencyPerInstance))
                    .WithMessage("Handler concurrency cannot exceed app concurrency.");
            });
    }

    private static bool HaveNoOverlappingHttpRoutes(ImmutableList<FunctionHandlerRequest> handlers)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return handlers.Where(handler => handler?.Trigger is HttpFunctionTriggerRequest)
            .SelectMany(handler =>
            {
                var trigger = (HttpFunctionTriggerRequest)handler.Trigger;
                return trigger.Methods?.Select(method =>
                    $"{FunctionTriggerRules.CanonicalizeRoute(trigger.Route)}:{method}") ?? [];
            })
            .All(seen.Add);
    }
}

public sealed class FunctionAppConfigurationValidator : AbstractValidator<FunctionAppConfiguration>
{
    public FunctionAppConfigurationValidator()
    {
        RuleFor(configuration => configuration.EnvironmentVariables)
            .Must(variables => variables is not null && variables.Values.All(value => value is not null))
            .WithMessage("Every environment variable requires a value.");
        RuleFor(configuration => configuration.SecretReferences).NotNull();
        RuleFor(configuration => configuration)
            .Must(configuration => HaveAllowedNames(
                configuration.EnvironmentVariables?.Keys,
                configuration.SecretReferences?.Keys))
            .WithMessage(InvalidNames);
        RuleFor(configuration => configuration)
            .Must(configuration => HaveNoCommonKey(
                configuration.EnvironmentVariables?.Keys,
                configuration.SecretReferences?.Keys))
            .WithMessage(CommonKey);
        RuleFor(configuration => configuration.SecretReferences)
            .Must(references => references is null || references.Values.All(reference =>
                reference is not null && ResourceTechnicalName.IsValid(reference.Secret) &&
                SecretKeyReferenceRules.ValidKey(reference.Key)))
            .WithMessage("Secret references require the name of a Secret and a valid key.");
    }

    private const string InvalidNames
        = "Configuration keys must be valid environment variable names and cannot override Pole runtime settings.";

    private const string CommonKey = "Environment variables and secret references cannot use the same key.";

    private static bool HaveAllowedNames(IEnumerable<string>? variables, IEnumerable<string>? secrets) =>
        variables is not null && secrets is not null && variables.Concat(secrets).All(IsAllowedEnvironmentName);

    private static bool HaveNoCommonKey(IEnumerable<string>? variables, IEnumerable<string>? secrets) =>
        variables is not null && secrets is not null &&
        !variables.Intersect(secrets, StringComparer.OrdinalIgnoreCase).Any();

    internal static bool IsAllowedEnvironmentName(string name) => !string.IsNullOrWhiteSpace(name) &&
        (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(character => char.IsLetterOrDigit(character) || character == '_') &&
        !name.StartsWith("PoleFunctions__", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("ASPNETCORE_URLS", StringComparison.OrdinalIgnoreCase) && !name.Equals(
            "DOTNET_EnableDiagnostics",
            StringComparison.OrdinalIgnoreCase);
}

public sealed class FunctionImageRequestValidator : AbstractValidator<FunctionImageRequest>
{
    public FunctionImageRequestValidator()
    {
        RuleFor(image => image.Server).NotEmpty();
        RuleFor(image => image.Name).NotEmpty();
        RuleFor(image => image.Tag).NotEmpty();
    }
}

public sealed class FunctionHandlerSpecValidator : AbstractValidator<FunctionHandlerRequest>
{
    public FunctionHandlerSpecValidator()
    {
        RuleFor(handler => handler.Name).NotEmpty().Matches("^[a-z][a-z0-9-]{0,62}$");
        RuleFor(handler => handler.MaxConcurrencyPerInstance).GreaterThan(0);
        RuleFor(handler => handler)
            .Custom((handler, context) =>
            {
                switch (handler.Trigger)
                {
                    case HttpFunctionTriggerRequest http when !FunctionTriggerRules.IsValidHttpRoute(http.Route) ||
                        http.Methods is null || http.Methods.Count == 0 || http.Methods.Any(method =>
                            !FunctionTriggerRules.AllowedHttpMethods.Contains(method)):
                        context.AddFailure(
                            nameof(handler.Trigger),
                            "HTTP route and at least one supported method are required.");
                        break;
                    case TimerFunctionTriggerRequest timer when !FunctionCronExpression.IsValid(timer.Cron) ||
                        timer.Retry is null || timer.Retry.MaxAttempts is <= 0 or > 10 ||
                        timer.Retry.BackoffSeconds is null ||
                        timer.Retry.BackoffSeconds.Any(delay => delay is < 0 or > 86400):
                        context.AddFailure(nameof(handler.Trigger), "Timer trigger requires cron and retry attempts.");
                        break;
                    case null:
                        context.AddFailure(nameof(handler.Trigger), "Trigger is required.");
                        break;
                }
            });
    }
}
