// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Declarations;
using Pole.Features.Postgres.Application.Endpoints;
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
///     The GitOps provider and the endpoints change a cluster only through commands. <c>ResourceCommandBoundaryTests</c> reads C# sources,
///     so this checks the compiled F# types, where no spelling hides a service.
///     <c>ResourceCommandFSharpBoundaryTests</c> checks the writes to collections.
/// </summary>
public sealed class PostgresCommandBoundaryTests
{
    private static readonly string Declarations = typeof(PostgresDeclarationExecution).Namespace!;
    private static readonly string Endpoints = typeof(PostgresClusterEndpoints).Namespace!;

    /// <summary>
    ///     What disclosing and rotating the password of a cluster gets. Both are operations on a credential and not on
    ///     the resource, so they stay outside the commands.
    /// </summary>
    private static readonly Type[] CredentialEndpoints =
    [
        typeof(GetPostgresClusterConnectionStringHandler),
        typeof(UpdatePostgresClusterPasswordHandler),
        // The private module with the steps of the rotation.
        typeof(UpdatePostgresClusterPasswordHandler).Assembly.GetType(
            $"{Endpoints}.UpdatePostgresClusterPasswordWorkflow",
            throwOnError: true)!,
    ];

    /// <summary>
    ///     Named reads and planning fences, the mediator, and what plans, authorizes or records a Git operation. Anything
    ///     else might change a cluster, so a new service is added here deliberately. <see cref="AdoptPostgresCluster" />
    ///     does write: it is a step inside the transaction of an adoption, and no user can send it.
    /// </summary>
    private static readonly HashSet<Type> AllowedToDeclarations =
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

    /// <summary>What reads a cluster for an answer, and the mediator for everything else.</summary>
    private static readonly HashSet<Type> AllowedToEndpoints =
    [
        typeof(AuthorizedNames),
        typeof(IActorContext),
        typeof(IGitOpsMutations),
        typeof(IMediator),
        typeof(ITenantPermissionEvaluator),
        typeof(LoadPostgresClusterById),
        typeof(LoadPostgresClusterPage),
        typeof(LoadResourceDeletionConnections),
        typeof(LoadResourceDeployment),
        typeof(LoadResourceDeployments),
        typeof(PostgresSettings),
        typeof(ReadPostgresManagedDatabaseCandidates),
    ];

    [Fact]
    public void Declarations_get_no_service_that_changes_a_cluster()
    {
        var entries = TypesOf(Declarations);

        Assert.Contains(typeof(PostgresDeclarationLifecycle), entries);
        AssertOnly(AllowedToDeclarations, entries);
    }

    [Fact]
    public void Endpoints_get_no_service_that_changes_a_cluster_except_those_of_its_credentials()
    {
        var entries = TypesOf(Endpoints);

        Assert.Contains(typeof(GetPostgresClusterHandler), entries);
        Assert.All(CredentialEndpoints, type => Assert.NotEmpty(Violations(type, AllowedToEndpoints)));
        AssertOnly(AllowedToEndpoints, [.. entries.Where(type => !BelongsToCredentials(type))]);
    }

    [Theory]
    [InlineData(typeof(ByDelegate))]
    [InlineData(typeof(ByContract))]
    [InlineData(typeof(ByRegisteredClass))]
    [InlineData(typeof(ByFunction))]
    [InlineData(typeof(ByLocator))]
    [InlineData(typeof(ByDatabase))]
    public void Guard_recognizes_a_service_that_changes_a_cluster(Type sample) =>
        Assert.Single(Violations(sample, AllowedToDeclarations));

    private static Type[] TypesOf(string @namespace) =>
    [
        .. typeof(PostgresDeclarationExecution).Assembly.GetTypes().Where(type => type.Namespace == @namespace),
    ];

    private static bool BelongsToCredentials(Type? type) => type is not null &&
        (CredentialEndpoints.Contains(type) || BelongsToCredentials(type.DeclaringType));

    private static void AssertOnly(HashSet<Type> allowed, Type[] entries)
    {
        var violations = entries.SelectMany(entry => Violations(entry, allowed)).Distinct().ToArray();
        Assert.True(violations.Length == 0, string.Join("\n", violations));
        // An entry that is gone must not leave its permission behind.
        Assert.Empty(allowed.Except(entries.SelectMany(Injected)));
    }

    private static IEnumerable<string> Violations(Type entry, HashSet<Type> allowed) => Injected(entry)
        .Where(service => service.Namespace != entry.Namespace && !allowed.Contains(service))
        .Select(service => $"{entry} gets {service.Name}");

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
