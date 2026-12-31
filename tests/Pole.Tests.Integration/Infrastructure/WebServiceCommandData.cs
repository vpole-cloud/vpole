// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The commands that the REST endpoints of web services send.</summary>
internal static class WebServiceCommandData
{
    /// <param name="data">The tenant of the service.</param>
    /// <param name="name">The name of the service.</param>
    /// <param name="spec">What the service runs. The connections of the service always stay.</param>
    /// <param name="seen">The state that the caller saw. Null sends no version.</param>
    /// <param name="secrets">The names of the Secrets that the specification refers to, by their IDs.</param>
    public static ConfigureWebService UpdateWebService(
        this IntegrationTestData data,
        string name,
        WebServiceSpecDto spec,
        WebServiceExposureMode exposure = WebServiceExposureMode.Public,
        int replicas = 2,
        ImmutableHashSet<string>? tags = null,
        string? computeProfile = null,
        WebService? seen = null,
        IReadOnlyDictionary<string, string>? secrets = null) => new(
        data.TenantId,
        name,
        spec.ToCommand(secrets),
        tags ?? [],
        exposure,
        replicas,
        computeProfile,
        seen is null ? null : [new ResourceVersion(seen.Id, seen.ConfigurationRevision)]);

    public static DeleteWebService DeleteWebService(
        this IntegrationTestData data,
        string name,
        string? confirmedConnections = null) => new(data.TenantId, name, ConfirmedConnections: confirmedConnections);

    public static WebServiceCommandSpec ToCommand(
        this WebServiceSpecDto spec,
        IReadOnlyDictionary<string, string>? secrets = null) => new(
        spec.Image is { } image ? new WebServiceImageReference(image.Server, image.Name, image.Tag) : null,
        // Some tests send a specification with missing parts.
        spec.Config is null
            ? null!
            : new WebServiceConfiguration(
                spec.Config.EnvironmentVariables,
                spec.Config.PortMappings,
                spec.Config.SecretEnvironmentReferences.ToImmutableDictionary(
                    pair => pair.Key,
                    pair => new WebServiceSecretKey(secrets![pair.Value.SecretId], pair.Value.Key)),
                ConnectionEnvironmentReferences: null),
        spec.Autoscaling,
        spec.Probes,
        spec.InternetAccess,
        spec.Metrics,
        spec.Command,
        spec.Args,
        spec.UserId);

    /// <summary>The stored form, for a service that a test seeds without a command.</summary>
    public static WebServiceSpec ToDomain(this WebServiceSpecDto spec) => spec.ToCommand()
        .ToDomain(
            spec.Image is { } image
                ? new ImageInfo(image.Server, image.Name, image.Tag, SecretName: null)
                : new UnboundSourceBuildImage(),
            spec.Config.SecretEnvironmentReferences.ToImmutableDictionary(
                pair => pair.Key,
                pair => new SecretEnvironmentReference(pair.Value.SecretId, pair.Value.Key)),
            spec.Config.ConnectionEnvironmentReferences.ToImmutableDictionary(
                pair => pair.Key,
                pair => new ConnectionEnvironmentReference(
                    pair.Value.ConnectionId,
                    pair.Value.ValueKind,
                    pair.Value.ConfigurationKey)));

    public static WebServiceSaved AssertSuccess(this MediatorResult<WebServiceCommandOutcome> result) =>
        result.AssertSuccess<WebServiceCommandOutcome>() switch
        {
            WebServiceSaved saved => saved,
            WebServiceCommandError error => throw new Xunit.Sdk.XunitException(
                $"Expected a saved web service, but received {error.Value}"),
        };

    /// <summary>The refusal of the command itself. A refusal of the authorization fails the test.</summary>
    public static object AssertFailure(this MediatorResult<WebServiceCommandOutcome> result) => Assert
        .IsType<WebServiceCommandError>(result.AssertSuccess<WebServiceCommandOutcome>().Value)
        .Value!;
}
