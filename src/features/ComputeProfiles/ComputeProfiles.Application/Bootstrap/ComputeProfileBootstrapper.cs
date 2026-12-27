// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Contracts;

namespace Pole.Features.ComputeProfiles.Application.Bootstrap;

public delegate Task BootstrapComputeProfiles(CancellationToken cancellationToken = default);

/// <summary>
///     Creates the default profile once a cluster is connected. It runs at every start and after every change of
///     the cluster, so a state that only an administrator can change is logged and never ends the server.
/// </summary>
public sealed class ComputeProfileBootstrapper(
    IServiceScopeFactory serviceScopeFactory,
    TimeProvider timeProvider,
    ILogger<ComputeProfileBootstrapper> logger
)
{
    public async Task BootstrapAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var loadDefault = scope.ServiceProvider.GetRequiredService<LoadDefaultComputeProfile>();
        if (await loadDefault(cancellationToken) is not null)
            return;

        var lookupDefaultDeploymentTarget = scope.ServiceProvider.GetRequiredService<LookupDefaultDeploymentTarget>();
        var targetResult = await lookupDefaultDeploymentTarget(cancellationToken);
        if (targetResult is not DeploymentTargetLookupDto target)
        {
            logger.LogInformation("The default compute profile is created when a cluster is connected.");
            return;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var profile = ComputeProfileFactory.Create(
            "default",
            "Default",
            "General-purpose profile for local and small installations.",
            ComputeProfileResourceRequirements.Create(
                ComputeProfileResourceQuantity.Create(250, 256),
                ComputeProfileResourceQuantity.Create(1000, 1024)),
            ComputeArchitecture.Any,
            extendedResources: [],
            allowedResourceTypes:
            [
                ResourceTypeId.Create("pole/web-service"),
                ResourceTypeId.Create("pole/redis"),
                ResourceTypeId.Create("pole/postgresql"),
                ResourceTypeId.Create("pole/seaweedfs"),
                ResourceTypeId.Create("pole/function-app"),
            ],
            AllTenantsComputeProfileAccess.Create(),
            [ComputeProfileTargetMapping.Create(target.Id)],
            isEnabled: true,
            isDefault: true,
            new ComputeProfileFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now));

        var persistCreated = scope.ServiceProvider.GetRequiredService<PersistBuiltInComputeProfile>();
        try
        {
            var persisted = await persistCreated(profile, cancellationToken);
            if (persisted is ComputeProfile)
            {
                logger.LogInformation(
                    "Bootstrapped default compute profile {ComputeProfileId} for deployment target {DeploymentTargetId}.",
                    profile.Id,
                    target.Id);
                return;
            }

            // An administrator, another replica or another delivery can be first.
            if (await loadDefault(cancellationToken) is not null)
                return;
            if (persisted is ComputeProfileTechnicalNameConflict)
                logger.LogWarning(
                    "There is no default compute profile, and the name {TechnicalName} belongs to another profile. Make one of the profiles the default.",
                    profile.TechnicalName);
            else
                logger.LogInformation(
                    "The default compute profile is created when deployment target {DeploymentTargetId} accepts workloads.",
                    target.Id);
            return;
        }
        catch (MongoException exception) when (IsDuplicateKey(exception))
        {
            // Another replica may have committed the unique default first. The durable state
            // below decides whether this was the expected bootstrap race.
        }

        if (await loadDefault(cancellationToken) is not null)
            return;

        throw new InvalidOperationException("The default compute profile could not be bootstrapped.");
    }

    private static bool IsDuplicateKey(MongoException exception) => exception switch
    {
        MongoWriteException
        {
            WriteError.Category: ServerErrorCategory.DuplicateKey,
        } => true,
        MongoCommandException { Code: 11000 or 11001 or 12582 } => true,
        _ => false,
    };
}
