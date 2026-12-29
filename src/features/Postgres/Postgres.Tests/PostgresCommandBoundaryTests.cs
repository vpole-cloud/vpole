// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Declarations;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Xunit;

namespace Pole.Features.Postgres.Tests;

/// <summary>
///     The GitOps provider changes a cluster only through commands. <c>ResourceCommandBoundaryTests</c> reads C# sources,
///     so this checks the compiled F# types, where no spelling hides a service.
///     <c>ResourceCommandFSharpBoundaryTests</c> checks the writes to collections.
/// </summary>
public sealed class PostgresCommandBoundaryTests
{
    private static readonly string Entries = typeof(PostgresDeclarationExecution).Namespace!;

    /// <summary>
    ///     Named reads and planning fences, the mediator, and what plans, authorizes or records a Git operation. Anything
    ///     else might change a cluster, so a new service is added here deliberately. <see cref="AdoptPostgresCluster" />
    ///     does write: it is a step inside the transaction of an adoption, and no user can send it.
    /// </summary>
    private static readonly HashSet<Type> Allowed =
    [
        typeof(AdoptPostgresCluster),
        typeof(CheckStorageProfileSize),
        typeof(FenceConsumerSecretPlanningSnapshot),
        typeof(FenceDeploymentTargetPlanningSnapshot),
        typeof(FenceIsolationScopePlanningSnapshot),
        typeof(FenceManagedSecretAdoption),
        typeof(FenceResourceDeploymentPlanningSnapshot),
        typeof(FindComputeProfileId),
        typeof(FindStorageProfileId),
        typeof(IGitLifecyclePlanGuard),
        typeof(IGitOperationCommands),
        typeof(IGitOpsMutations),
        typeof(IMediator),
        typeof(LoadConsumerSecretPlanningSnapshot),
        typeof(LoadIsolationScopePlanningSnapshot),
        typeof(LoadResourceConnectionCascadePlanning),
        typeof(LoadResourceDeploymentPlanningSnapshot),
        typeof(MongoRunTransaction),
        typeof(PostgresManagedDatabaseGuard),
        typeof(PostgresSettings),
        typeof(ReadBootstrapSecret),
        typeof(ReadManagedSecretAdoption),
        typeof(ResolveDeploymentTargetPlanningSnapshot),
        typeof(ResolveOnlyDeploymentTarget),
        typeof(SelectPlacementCompute),
        typeof(SelectPlacementStorage),
    ];

    [Fact]
    public void Declarations_get_no_service_that_changes_a_cluster()
    {
        var entries = typeof(PostgresDeclarationExecution).Assembly
            .GetTypes()
            .Where(type => type.Namespace == Entries)
            .ToArray();

        Assert.Contains(typeof(PostgresDeclarationLifecycle), entries);
        Assert.Empty(entries.SelectMany(Violations));
        // An entry that is gone must not leave its permission behind.
        Assert.Empty(Allowed.Except(entries.SelectMany(Injected)));
    }

    [Theory]
    [InlineData(typeof(ByDelegate))]
    [InlineData(typeof(ByContract))]
    [InlineData(typeof(ByRegisteredClass))]
    [InlineData(typeof(ByFunction))]
    [InlineData(typeof(ByLocator))]
    [InlineData(typeof(ByDatabase))]
    public void Guard_recognizes_a_service_that_changes_a_cluster(Type sample) => Assert.Single(Violations(sample));

    private static IEnumerable<string> Violations(Type entry) => Injected(entry)
        .Where(service => service.Namespace != Entries && !Allowed.Contains(service))
        .Select(service => $"{entry.Name} gets {service.Name}");

    /// <summary>A delegate, an interface or a registered class of the platform that a type or a function takes.</summary>
    private static IEnumerable<Type> Injected(Type entry) => entry
        .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .Concat<MethodBase>(
            entry.GetMethods(
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .SelectMany(method => method.GetParameters())
        .Select(parameter => parameter.ParameterType)
        .Where(IsService)
        .Distinct();

    private static bool IsService(Type type) => ReachesEverything.Contains(type) ||
        type.Namespace?.StartsWith("Pole.", StringComparison.Ordinal) == true &&
        (typeof(Delegate).IsAssignableFrom(type) || (type.IsInterface && type != typeof(IDeclarationFailure)) ||
            Registered.Contains(type) || type == typeof(MongoRunTransaction));

    /// <summary>With one of these a type can get any service or collection without naming it.</summary>
    private static readonly HashSet<Type> ReachesEverything =
        [typeof(IServiceProvider), typeof(IServiceScopeFactory), typeof(IMongoDatabase), typeof(IMongoClient)];

    private static readonly HashSet<Type> Registered =
    [
        .. new ServiceCollection().AddPostgresFeature(new ConfigurationBuilder().Build())
            .Select(descriptor => descriptor.ServiceType),
    ];

    private sealed class ByDelegate(
        PersistUpdatedPostgresCluster persist
    )
    {
        public PersistUpdatedPostgresCluster Persist { get; } = persist;
    }

    private sealed class ByContract(
        IResourceRegistrar registrar,
        IMongoCollection<object> read
    )
    {
        public (IResourceRegistrar, IMongoCollection<object>) Services { get; } = (registrar, read);
    }

    private sealed class ByRegisteredClass(
        PostgresProvisioning provisioning,
        IMediator mediator
    )
    {
        public (PostgresProvisioning, IMediator) Services { get; } = (provisioning, mediator);
    }

    private sealed class ByLocator(
        IServiceProvider services
    )
    {
        public IServiceProvider Services { get; } = services;
    }

    private sealed class ByDatabase(
        IMongoDatabase database
    )
    {
        public IMongoDatabase Database { get; } = database;
    }

    private static class ByFunction
    {
        public static Task DeleteAsync(RequestResourceDeploymentDeletion delete, string id) =>
            Task.FromResult((delete, id));
    }
}
