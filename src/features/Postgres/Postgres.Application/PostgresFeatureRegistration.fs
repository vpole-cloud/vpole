// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application

open System
open System.Net
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Options
open Pole.Features.Backups.Contracts
open Pole.Features.Postgres.Application.Backups
open Pole.ASP.Helpers
open Pole.Database
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Endpoints
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Application.Kubernetes
open Pole.Features.Postgres.Application.Search
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.Search.Contracts
open Pole.Features.Realtime.Contracts
open Pole.Features.Telemetry.Contracts
open Pole.Features.Postgres.Application.Jobs
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Retention
open System.Linq.Expressions
open System.Threading
open System.Threading.Tasks
open Hangfire

[<AbstractClass; Sealed>]
type PostgresFeatureRegistration =
    /// The feature's permissions and how the Mediator finds the group of a targeted cluster, also by its resource
    /// type for a backup policy that names the cluster as its source.
    [<System.Runtime.CompilerServices.Extension>]
    static member AddPostgresAuthorization(services: IServiceCollection) =
        services
            .AddTenantPermissions(PostgresPermissions.Set)
            .AddResourceGroupLocator<PostgresCluster, PostgresClusterGroupLocator>(
                PostgresClusterGroupLocator.NotFound,
                PostgresClusterGroupLocator.Named
            )

    [<System.Runtime.CompilerServices.Extension>]
    static member AddPostgresFeature(services: IServiceCollection, configuration: IConfiguration) =
        PostgresFeatureRegistration.AddPostgresAuthorization(services) |> ignore
        services.AddSingleton(PostgresAudit.Actions) |> ignore
        services.AddSingleton(PostgresTelemetry.Resource) |> ignore
        services.AddSingleton(RealtimeTopic.GroupScoped<PostgresCluster>("postgres", PostgresPermissions.Read))
        |> ignore

        services.AddSingleton<SearchSourceType>(PostgresSearchProjection.SourceType)
        |> ignore

        services
            .AddOptions<PostgresSettings>()
            .Bind(configuration.GetSection(PostgresSettings.SectionName))
            .Validate(
                Func<PostgresSettings, bool>(fun settings ->
                    settings.SupportedVersions.From > 0
                    && settings.SupportedVersions.``To`` >= settings.SupportedVersions.From
                    && not (String.IsNullOrWhiteSpace(settings.OperatorImage.Server))
                    && not (String.IsNullOrWhiteSpace(settings.OperatorImage.Name))),
                "PostgreSQL requires ordered positive version bounds, and nonblank image server/name values."
            )
            .ValidateOnStart()
        |> ignore

        services.TryAddSingleton<PostgresSettings>(
            Func<IServiceProvider, PostgresSettings>(fun serviceProvider ->
                serviceProvider.GetRequiredService<IOptions<PostgresSettings>>().Value)
        )
        |> ignore

        services.TryAddSingleton<PostgresClusterCountQuota>() |> ignore

        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, PostgresClusterCountQuota>())
        |> ignore

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQuotaProfile, PostgresQuotaProfile>())
        |> ignore

        PostgresPersistenceRegistration.addPostgresPersistence services |> ignore

        services.AddSingleton<ResourceConnectionSourceCapability>(
            ResourceConnectionSourceCapability(PostgresResourceDeployment.ResourceType)
        )
        |> ignore

        services.TryAddScoped<RunMongoOutcomeTransaction<UpdatePostgresClusterPasswordOutcome>>(
            Func<IServiceProvider, RunMongoOutcomeTransaction<UpdatePostgresClusterPasswordOutcome>>
                (fun serviceProvider ->
                    RunMongoOutcomeTransaction<UpdatePostgresClusterPasswordOutcome>(fun operation cancellationToken ->
                        serviceProvider
                            .GetRequiredService<MongoRunTransaction>()
                            .InvokeOutcomeAsync<UpdatePostgresClusterPasswordOutcome>(operation, cancellationToken)))
        )
        |> ignore

        services.TryAddSingleton<ResolveBackupStorageHost>(
            Func<IServiceProvider, ResolveBackupStorageHost>(fun _ ->
                ResolveBackupStorageHost(fun host ct -> Dns.GetHostAddressesAsync(host, ct)))
        )
        |> ignore

        services.TryAddSingleton<DialBackupStorage>(
            Func<IServiceProvider, DialBackupStorage>(fun _ -> DialBackupStorage(BackupStorageConnection.dial))
        )
        |> ignore

        services.TryAddScoped<PostgresBackupCatalog>() |> ignore
        services.AddScoped<PostgresBackupRecovery>() |> ignore
        services.AddScoped<IBackupProvider, PostgresBackupProvider>() |> ignore
        services.TryAddScoped<RestoredPostgresCreator>() |> ignore
        services.AddScoped<PostgresManagedDatabaseRecoveryJob>() |> ignore
        services.AddScoped<PostgresRetentionJob>() |> ignore
        services.AddScoped<PostgresStopFenceJob>() |> ignore
        services.AddDeletedResourceRetention() |> ignore
        services.TryAddSingleton<TimeProvider>(TimeProvider.System) |> ignore
        services.TryAddScoped<PostgresResourceDeploymentAdapter>() |> ignore
        services.TryAddScoped<PostgresResourceDeploymentObserver>() |> ignore
        services.TryAddScoped<PostgresResourceDeploymentChangeSource>() |> ignore

        services.AddSingleton(
            ResourceDeploymentObserverDescriptor.Create<
                PostgresResourceDeploymentObserver,
                PostgresResourceDeploymentChangeSource
             >(
                PostgresResourceDeployment.ResourceType
            )
        )
        |> ignore

        services.TryAddSingleton<IPostgresClusterDeploymentManager, PostgresClusterDeploymentManager>()
        |> ignore

        services.AddSingleton(PostgresResourceDeploymentAdapterRegistration.Descriptor)
        |> ignore

        services.AddSingleton<ResourceIngressPolicyDefinition>(PostgresIngressPolicyDefinitions.Replication)
        |> ignore

        services.AddSingleton<ResourceIngressPolicyDefinition>(PostgresIngressPolicyDefinitions.Operator)
        |> ignore

        services


    [<System.Runtime.CompilerServices.Extension>]
    static member SchedulePostgresRecurringJobs(services: IServiceProvider) =
        let parameter = Expression.Parameter(typeof<PostgresManagedDatabaseRecoveryJob>, "job")
        let call = Expression.Call(parameter, "RecoverAsync", null, Expression.Constant(CancellationToken.None))
        let expression = Expression.Lambda<Func<PostgresManagedDatabaseRecoveryJob, Task>>(call, parameter)
        RecurringJob.AddOrUpdate<PostgresManagedDatabaseRecoveryJob>(
            "reconcile-postgres-managed-databases", expression, Cron.Minutely)

        let retention = Expression.Parameter(typeof<PostgresRetentionJob>, "job")
        let erase = Expression.Call(retention, "ProcessAsync", null, Expression.Constant(CancellationToken.None))
        RecurringJob.AddOrUpdate<PostgresRetentionJob>(
            "postgres-retention", Expression.Lambda<Func<PostgresRetentionJob, Task>>(erase, retention), Cron.Minutely)

        let fence = Expression.Parameter(typeof<PostgresStopFenceJob>, "job")
        let step = Expression.Call(fence, "ProcessAsync", null, Expression.Constant(CancellationToken.None))
        RecurringJob.AddOrUpdate<PostgresStopFenceJob>(
            "postgres-stop-fence", Expression.Lambda<Func<PostgresStopFenceJob, Task>>(step, fence), Cron.Minutely)
        services
