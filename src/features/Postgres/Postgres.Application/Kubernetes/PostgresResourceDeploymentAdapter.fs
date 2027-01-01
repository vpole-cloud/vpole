// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Kubernetes

open System
open System.Runtime.ExceptionServices
open System.Collections.Immutable
open System.Threading.Tasks
open Pole.Features.Core.Kubernetes
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Domain
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Workloads

[<RequireQualifiedAccess>]
module PostgresIngressPolicyDefinitions =
    [<Literal>]
    let ReplicationPurpose = "postgres-replication"

    [<Literal>]
    let OperatorPurpose = "postgres-operator"

    [<Literal>]
    let OperatorSourceName = "postgres/operator"

    let private workloadLabels (request: ResourceIngressPolicyRequest) =
        ImmutableDictionary<string, string>.Empty
            .Add(PoleMetadataKeys.TenantId, request.TenantId)
            .Add(PoleMetadataKeys.RuntimeCellId, request.RuntimeCellId)
            .Add(PoleMetadataKeys.ResourceDeploymentId, request.ResourceDeploymentId)

    let Replication =
        ResourceIngressPolicyDefinition(
            PostgresResourceDeployment.ResourceType,
            ReplicationPurpose,
            false,
            Func<ImmutableList<NetworkPort>, bool>(fun ports -> ports.Count = 1 && ports[0].Value = 5432),
            Func<ResourceIngressPolicyRequest, ImmutableDictionary<string, string>>(workloadLabels),
            Func<ResourceIngressPolicyRequest, ResourceIngressPolicyTargetSources, ResourceIngressPolicyNetworkSource>
                (fun request _ ->
                    ResourceIngressPolicyPodSource(
                        request.KubernetesNamespace,
                        ImmutableDictionary<string, string>.Empty
                            .Add(PoleMetadataKeys.TenantId, request.TenantId)
                            .Add(PoleMetadataKeys.ResourceId, request.ResourceId)
                            .Add(PoleMetadataKeys.ResourceDeploymentId, request.ResourceDeploymentId)
                    ))
        )

    let Operator =
        ResourceIngressPolicyDefinition(
            PostgresResourceDeployment.ResourceType,
            OperatorPurpose,
            false,
            Func<ImmutableList<NetworkPort>, bool>(fun ports ->
                ports.Count = 2
                && (ports |> Seq.map (fun port -> port.Value) |> Seq.sort |> Seq.toArray) = [| 5432; 8000 |]),
            Func<ResourceIngressPolicyRequest, ImmutableDictionary<string, string>>(workloadLabels),
            Func<ResourceIngressPolicyRequest, ResourceIngressPolicyTargetSources, ResourceIngressPolicyNetworkSource>
                (fun _ sources -> sources.Get(OperatorSourceName))
        )

type PostgresResourceDeploymentAdapter
    (
        loadCluster: LoadPostgresClusterById,
        ensureProjection: EnsureManagedSecretProjection,
        deploymentManager: IPostgresClusterDeploymentManager,
        kubernetesClientProvider: IKubernetesClientProvider,
        reconcileIngressPolicy: ReconcileResourceIngressPolicy
    ) =

    let ingressRequest (deployment: ResourceDeploymentReconciliationSnapshot) purpose ports =
        ResourceIngressPolicyRequest(
            deployment.TenantId,
            deployment.ResourceType,
            deployment.ResourceId,
            deployment.Id,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            deployment.Placement.KubernetesNamespace,
            purpose,
            deployment.DesiredGeneration,
            deployment.Placement.TargetWorkloadConfigurationRevision,
            ImmutableList.CreateRange<NetworkPort>(ports |> Seq.map NetworkPort.Create)
        )

    let ingressApplied (outcome: ReconcileResourceIngressPolicyOutcome) =
        outcome.Value :? ResourceIngressPolicyApplied

    let ensureApplyIngress deployment cancellationToken =
        task {
            let! replication =
                reconcileIngressPolicy.Invoke(
                    ingressRequest deployment PostgresIngressPolicyDefinitions.ReplicationPurpose [ 5432 ],
                    cancellationToken
                )

            if not (ingressApplied replication) then
                return
                    Some(
                        "PostgresReplicationIngressUnavailable",
                        "The PostgreSQL replication ingress policy is not ready."
                    )
            else
                let! operator =
                    reconcileIngressPolicy.Invoke(
                        ingressRequest deployment PostgresIngressPolicyDefinitions.OperatorPurpose [ 5432; 8000 ],
                        cancellationToken
                    )

                return
                    if ingressApplied operator then
                        None
                    else
                        Some(
                            "PostgresOperatorIngressUnavailable",
                            "The PostgreSQL operator ingress policy is not ready."
                        )
        }

    let ensureDeleteIngress deployment cancellationToken =
        task {
            let! replication =
                reconcileIngressPolicy.Invoke(
                    ingressRequest deployment PostgresIngressPolicyDefinitions.ReplicationPurpose [],
                    cancellationToken
                )

            let! operator =
                reconcileIngressPolicy.Invoke(
                    ingressRequest deployment PostgresIngressPolicyDefinitions.OperatorPurpose [],
                    cancellationToken
                )

            return
                if not (ingressApplied replication) then
                    Some(
                        "PostgresReplicationIngressCleanupUnavailable",
                        "The PostgreSQL replication ingress policy could not be closed."
                    )
                elif not (ingressApplied operator) then
                    Some(
                        "PostgresOperatorIngressCleanupUnavailable",
                        "The PostgreSQL operator ingress policy could not be closed."
                    )
                else
                    None
        }

    let validateContext (context: ResourceDeploymentReconciliationContext) =
        if context.Deployment.ResourceType <> PostgresResourceDeployment.ResourceType then
            Some(
                ResourceDeploymentAdapterResult.Failed.Create(
                    "ResourceTypeMismatch",
                    "The resource deployment is not PostgreSQL.",
                    false
                )
            )
        elif isNull context.Deployment.Placement.Storage then
            Some(
                ResourceDeploymentAdapterResult.Failed.Create(
                    "StorageConfigurationMissing",
                    "The PostgreSQL placement does not contain resolved storage configuration.",
                    false
                )
            )
        else
            None

    let failed code message retryable =
        ResourceDeploymentAdapterResult.Failed.Create(code, message, retryable) :> ResourceDeploymentAdapterResult

    let succeeded () =
        ResourceDeploymentAdapterResult.Succeeded.Create() :> ResourceDeploymentAdapterResult

    /// The replication and operator rules stay open until the erasure: the operator stops the instances through them.
    let stop (deployment: ResourceDeploymentReconciliationSnapshot) (cluster: PostgresCluster) ct =
        task {
            let! kubernetes = kubernetesClientProvider.GetAsync(deployment.Placement.DeploymentTargetId, ct)

            let! outcome =
                deploymentManager.StopAsync(
                    kubernetes,
                    { ClusterId = cluster.Id
                      NamespaceName = deployment.Placement.KubernetesNamespace
                      DeploymentId = deployment.Id
                      Generation = deployment.DesiredGeneration },
                    ct
                )

            return
                match outcome with
                | PostgresClusterStopOutcome.Stopped -> succeeded ()
                | PostgresClusterStopOutcome.StartedLater ->
                    failed
                        "PostgresStartedLater"
                        "A newer request has started this PostgreSQL cluster, so this one did not stop it."
                        true
                | PostgresClusterStopOutcome.OwnedByAnother ->
                    failed
                        "KubernetesOwnershipConflict"
                        "The PostgreSQL cluster in Kubernetes belongs to another deployment."
                        false
        }

    let notActive message = failed "PostgresNotActive" message false

    /// A deletion can be accepted while an apply runs. Its stop may then find no cluster and report success, and the apply
    /// creates one afterwards. So whoever has written looks again: a deleted cluster stops, and an erased one goes.
    let undoIfDeleted (deployment: ResourceDeploymentReconciliationSnapshot) (applied: PostgresCluster) ct =
        task {
            let! current = loadCluster.Invoke(deployment.TenantId, deployment.ResourceId, ct)

            match current with
            | Some current when not current.IsDeleted -> return None
            | Some current when (current.Lifecycle :? DeletingPostgresClusterLifecycle) ->
                let! stopped = stop deployment current ct
                return Some stopped
            | _ ->
                let! kubernetes = kubernetesClientProvider.GetAsync(deployment.Placement.DeploymentTargetId, ct)

                do!
                    deploymentManager.DeleteAsync(
                        kubernetes,
                        applied.Id,
                        deployment.Placement.KubernetesNamespace,
                        ct
                    )

                return Some(notActive "The PostgreSQL cluster was erased during this deployment.")
        }

    interface IResourceDeploymentAdapter with
        // CloudNativePG runs its instance manager in the PostgreSQL pods, where it works through the Kubernetes API.
        member _.ResolveEgressAsync(_, _) =
            task {
                return
                    ResourceEgressRules(
                        ImmutableList.Create(NetworkPort.Create 5432),
                        ImmutableList.Create DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
                        ImmutableList.Create DeploymentTargetNetworkDestinationsDto.BackupStorageName,
                        false
                    )
            }

        member _.ResolveMetricsPortsAsync(_, _) =
            Task.FromResult PostgresTelemetry.Resource.Sources.MetricsPorts

        member _.ApplyAsync(context, cancellationToken) =
            task {
                match validateContext context with
                | Some failure -> return failure :> ResourceDeploymentAdapterResult
                | None ->
                    let deployment = context.Deployment
                    let! cluster = loadCluster.Invoke(deployment.TenantId, deployment.ResourceId, cancellationToken)

                    match cluster with
                    | None ->
                        return
                            ResourceDeploymentAdapterResult.Failed.Create(
                                "PostgresClusterNotFound",
                                "The logical PostgreSQL cluster no longer exists.",
                                false
                            )
                            :> ResourceDeploymentAdapterResult
                    | Some cluster when cluster.IsPrepared ->
                        return
                            ResourceDeploymentAdapterResult.Failed.Create(
                                "PostgresConfigurationPending",
                                "The PostgreSQL cluster is awaiting complete configuration.",
                                true
                            )
                            :> ResourceDeploymentAdapterResult
                    | Some cluster when (cluster.Lifecycle :? DeletingPostgresClusterLifecycle) ->
                        return! stop deployment cluster cancellationToken
                    | Some cluster when cluster.IsDeleted ->
                        return notActive "The PostgreSQL cluster is being erased."
                    | Some cluster ->
                        if not (String.IsNullOrWhiteSpace deployment.Placement.Compute.RuntimeClassName) then
                            return
                                ResourceDeploymentAdapterResult.Failed.Create(
                                    "ComputeRuntimeClassUnsupported",
                                    "CloudNativePG compute profiles cannot specify a runtime class.",
                                    false
                                )
                                :> ResourceDeploymentAdapterResult
                        else
                            let! ingressFailure =
                                ensureApplyIngress deployment cancellationToken

                            match ingressFailure with
                            | Some(code, message) ->
                                return
                                    ResourceDeploymentAdapterResult.Failed.Create(code, message, true)
                                    :> ResourceDeploymentAdapterResult
                            | None ->
                                let! projectionResult =
                                    ensureProjection.Invoke(
                                        EnsureManagedSecretProjectionRequest(
                                            deployment.TenantId,
                                            PostgresManagedSecret.owner cluster.Id,
                                            deployment.Id
                                        ),
                                        cancellationToken
                                    )

                                match projectionResult.Value with
                                | :? ManagedSecretUnavailable ->
                                    return
                                        ResourceDeploymentAdapterResult.Failed.Create(
                                            "PostgresSecretProjectionUnavailable",
                                            "The managed credential projection is not ready.",
                                            true
                                        )
                                        :> ResourceDeploymentAdapterResult
                                | :? SecretProjectionReference as projection ->
                                    let storage = deployment.Placement.Storage

                                    let metadata =
                                        { DeploymentId = deployment.Id
                                          IsolationScopeId = deployment.IsolationScopeId
                                          RuntimeCellId = deployment.RuntimeCellId
                                          DeploymentTargetId = deployment.Placement.DeploymentTargetId
                                          Generation = deployment.DesiredGeneration }

                                    let! kubernetes =
                                        kubernetesClientProvider.GetAsync(
                                            deployment.Placement.DeploymentTargetId,
                                            cancellationToken
                                        )

                                    let! applied =
                                        task {
                                            try
                                                let! outcome =
                                                    deploymentManager.ApplyAsync(
                                                        kubernetes,
                                                        cluster,
                                                        projection,
                                                        deployment.Placement.KubernetesNamespace,
                                                        storage.StorageClassName,
                                                        PostgresResourceDeploymentMappings.kubernetesCompute
                                                            deployment.Placement.Compute,
                                                        metadata,
                                                        cancellationToken
                                                    )

                                                return Ok outcome
                                            with error when not cancellationToken.IsCancellationRequested ->
                                                // A failed apply can have written the cluster too.
                                                return Error(ExceptionDispatchInfo.Capture error)
                                        }

                                    let! undone = undoIfDeleted deployment cluster cancellationToken

                                    match undone, applied with
                                    | Some result, _ -> return result
                                    | None, Error failure ->
                                        failure.Throw()
                                        return invalidOp "Unreachable."
                                    | None, Ok PostgresClusterApplyOutcome.StoppedLater ->
                                        return
                                            failed
                                                "PostgresStoppedLater"
                                                "A newer request has stopped this PostgreSQL cluster, so this one did not start it."
                                                true
                                    | None, Ok PostgresClusterApplyOutcome.Applied ->
                                        let host =
                                            $"{PostgresClusterKubernetesBuilder.buildReadWriteServiceName cluster.Id}.{deployment.Placement.KubernetesNamespace}.svc.cluster.local"

                                        return
                                            ResourceDeploymentAdapterResult.Succeeded.Create(
                                                [ ResourceDeploymentEndpointDto.Create(
                                                      "PostgreSql",
                                                      host,
                                                      5432,
                                                      "postgresql"
                                                  ) ]
                                            )
                                            :> ResourceDeploymentAdapterResult

                                | _ -> return invalidOp "Unexpected managed Secret projection outcome."

            }

        member _.DeleteAsync(context, cancellationToken) =
            task {
                match validateContext context with
                | Some failure -> return failure :> ResourceDeploymentAdapterResult
                | None ->
                    let deployment = context.Deployment
                    let! ingressFailure = ensureDeleteIngress deployment cancellationToken

                    match ingressFailure with
                    | Some(code, message) ->
                        return
                            ResourceDeploymentAdapterResult.Failed.Create(code, message, true)
                            :> ResourceDeploymentAdapterResult
                    | None ->
                        let! cluster = loadCluster.Invoke(deployment.TenantId, deployment.ResourceId, cancellationToken)

                        match cluster with
                        | None ->
                            return
                                ResourceDeploymentAdapterResult.Failed.Create(
                                    "PostgresClusterNotFound",
                                    "The logical PostgreSQL cluster no longer exists.",
                                    false
                                )
                                :> ResourceDeploymentAdapterResult
                        | Some cluster ->
                            let! kubernetes =
                                kubernetesClientProvider.GetAsync(
                                    deployment.Placement.DeploymentTargetId,
                                    cancellationToken
                                )

                            do!
                                deploymentManager.DeleteAsync(
                                    kubernetes,
                                    cluster.Id,
                                    deployment.Placement.KubernetesNamespace,
                                    cancellationToken
                                )

                            return ResourceDeploymentAdapterResult.Succeeded.Create() :> ResourceDeploymentAdapterResult
            }

[<AbstractClass; Sealed>]
type PostgresResourceDeploymentAdapterRegistration =
    static member Descriptor =
        ResourceDeploymentAdapterDescriptor.Create<PostgresResourceDeploymentAdapter>(
            PostgresResourceDeployment.ResourceType,
            ResourcePlacementCapability.SingleTarget
        )
