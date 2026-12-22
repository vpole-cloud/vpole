// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Application;
using Pole.Features.ComputeProfiles.Application;
using Pole.Features.ComputeProfiles.Application.Bootstrap;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Validation;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Outbox.Application;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Tenants.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

public sealed class ComputeProfileProductionDiTests
{
    private readonly IMongoDatabase database
        = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=100").GetDatabase("di-only");

    [Fact]
    public void FeatureRegistration_ResolvesTheComputeProfileCapabilityGraph()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMongoClient>(database.Client);
        services.AddSingleton(database);
        services.AddSingleton<MongoRunTransaction>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IKubernetesClientProvider>(new FixedKubernetesClientProvider(null!));
        services.AddSingleton<EnsureTenantsExist>((_, _) => Task.FromResult<EnsureTenantsExistOutcome>(
            new TenantsExist()));
        services.AddSingleton<AdmitDeploymentTargetForWorkload>((_, _) =>
            Task.FromException<AdmitDeploymentTargetForWorkloadOutcome>(
                new NotSupportedException("The DI graph test does not invoke admission.")));
        services.AddSingleton<ApplyDeploymentTargetReferenceChanges>((
            request, _,
            _) => Task.FromResult<ApplyDeploymentTargetReferenceChangesOutcome>(
            new DeploymentTargetReferencesChanged()));
        services.AddSingleton<EnsureComputeProfileUnreferenced>((
            _, _,
            _) => Task.FromResult<EnsureComputeProfileUnreferencedOutcome>(new ComputeProfileUnreferenced()));
        services.AddSingleton<EnsureComputeProfileTargetsUnreferenced>((
            _, _,
            _) => Task.FromResult<EnsureComputeProfileTargetsUnreferencedOutcome>(
            new ComputeProfileTargetsUnreferenced()));
        services.AddOutboxPersistence();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddComputeProfilesFeature();

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType.Name.Contains("Legacy", StringComparison.Ordinal));
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(ResolveComputeProfile) &&
                descriptor.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(ResolveComputeProfiles) &&
                descriptor.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(FenceResolvedComputeProfiles) &&
                descriptor.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(BootstrapComputeProfiles) &&
                descriptor.Lifetime == ServiceLifetime.Singleton);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        AssertResolved<LoadComputeProfileById>(scope.ServiceProvider);
        AssertResolved<LoadDefaultComputeProfile>(scope.ServiceProvider);
        AssertResolved<LoadComputeProfilePage>(scope.ServiceProvider);
        AssertResolved<LoadAvailableComputeProfiles>(scope.ServiceProvider);
        AssertResolved<PersistCreatedComputeProfile>(scope.ServiceProvider);
        AssertResolved<PersistUpdatedComputeProfile>(scope.ServiceProvider);
        AssertResolved<DeleteComputeProfile>(scope.ServiceProvider);
        AssertResolved<ResolveComputeProfile>(scope.ServiceProvider);
        AssertResolved<ResolveComputeProfiles>(scope.ServiceProvider);
        AssertResolved<FenceResolvedComputeProfiles>(scope.ServiceProvider);
        AssertResolved<ValidateComputeProfileTenantAccess>(scope.ServiceProvider);
        AssertResolved<ValidateComputeProfileTargetMappings>(scope.ServiceProvider);
        AssertResolved<BootstrapComputeProfiles>(provider);
    }

    private static void AssertResolved<T>(IServiceProvider provider)
        where T : notnull => Assert.NotNull(provider.GetRequiredService<T>());
}
