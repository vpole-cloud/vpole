// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Endpoints;

namespace Pole.Features.ResourceConnections.Application;

public static class ResourceConnectionHttpProblemMappings
{
    public static HttpProblem MapResourceMissing(ConnectionResourceMissing _) => Problem(
        404,
        "resource-connections.resource-not-found",
        "Resource not found");

    /// <summary>
    ///     The same problem the Mediator answers for a hidden or missing connection
    ///     (<see cref="ResourceConnectionGroupLocator.NotFound" />), so a connection removed after authorization looks
    ///     the same.
    /// </summary>
    public static HttpProblem MapNotFound(ResourceConnectionNotFound error) => new(
        404,
        PoleProblemTypeId.FromCode(ResourceConnectionGroupLocator.NotFound.Code),
        ResourceConnectionGroupLocator.NotFound.Title,
        ResourceConnectionGroupLocator.NotFound.Code,
        extensions: new Dictionary<string, object> { [ResourceConnectionGroupLocator.NotFound.ResourceIdName] = error.Id });

    public static HttpProblem MapCommandError(ResourceConnectionCommandError error) => error switch
    {
        ResourceConnectionNameNotFound missing => new HttpProblem(
            404,
            PoleProblemTypeId.FromCode(ResourceConnectionGroupLocator.NotFound.Code),
            ResourceConnectionGroupLocator.NotFound.Title,
            ResourceConnectionGroupLocator.NotFound.Code,
            extensions: new Dictionary<string, object> { ["resourceName"] = missing.Name }),
        ConnectionNameAlreadyExists => Problem(
            409,
            "resource-connections.name-exists",
            "Connection name already exists"),
        ConnectionSourceUnsupported => Problem(
            422,
            "resource-connections.source-unsupported",
            "Source is not supported"),
        ConnectionEndpointUnsupported => Problem(
            422,
            "resource-connections.endpoint-unsupported",
            "Endpoint is not supported"),
        ConnectionResourceMissing missing => MapResourceMissing(missing),
        ConnectionSourceHasNoPlacements => Problem(
            422,
            "resource-connections.source-has-no-placement",
            "Source has no deployment"),
        ConnectionPlacementDeleting => Problem(
            409,
            "resource-connections.deployment-deleting",
            "A deployment is deleting"),
        ConnectionDestinationTargetMissing => Problem(
            422,
            "resource-connections.destination-target-missing",
            "Destination target is missing"),
        ConnectionDestinationTargetAmbiguous => Problem(
            422,
            "resource-connections.destination-target-ambiguous",
            "Destination target is ambiguous"),
        ResourceConnectionVersionChanged => Problem(
            412,
            "resource-connections.version-changed",
            "Connection changed after you read it"),
        ResourceConnectionDeletionConflict => Problem(
            409,
            "resource-connections.deletion-conflict",
            "Connection deletion conflicted"),
        ResourceConnectionGitOwned => Problem(
            409,
            "resource-connections.git-owned",
            "Connection configuration is managed by Git"),
        ActorDeclined declined => ActorHttpProblemMappings.MapActorDeclined(declined),
    };

    private static HttpProblem Problem(
        int status,
        string code,
        string title) => new(status, PoleProblemTypeId.FromCode(code), title, code);
}
