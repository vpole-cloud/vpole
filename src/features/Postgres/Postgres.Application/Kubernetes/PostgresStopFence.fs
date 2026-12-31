// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Kubernetes

open System
open System.Globalization
open System.Net
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open k8s
open k8s.Autorest
open k8s.Models
open Pole.Features.Core.Kubernetes

[<RequireQualifiedAccess>]
type PostgresFenceOutcome =
    | Fenced
    | Lifted
    | Unchanged

/// The operator stops only a healthy cluster, so a session that was open before the deletion could go on in an unhealthy
/// one. A short fence ends PostgreSQL once and with it every session. New ones are refused, because the network is closed.
[<RequireQualifiedAccess>]
module PostgresStopFence =
    let Duration = TimeSpan.FromMinutes 1.0

    [<Literal>]
    let private Port = "5432"

    type private Decision =
        | Set
        | Lift
        | Keep

    let private waitsForHealthy (cluster: JsonObject) =
        match cluster["status"] with
        | :? JsonObject as status ->
            match status["conditions"] with
            | :? JsonArray as conditions ->
                conditions
                |> Seq.exists (fun condition ->
                    string condition["type"] = PostgresHibernation.Annotation
                    && string condition["reason"] = "WaitingForHealthy")
            | _ -> false
        | _ -> false

    /// A damaged date and one in the future end the fence too. Otherwise it could stay until the erasure.
    let private isOver (now: DateTimeOffset) (fencedAt: string) =
        match
            DateTimeOffset.TryParseExact(fencedAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        with
        | true, since -> now < since || now - since >= Duration
        | false, _ -> true

    let private decide (stop: PostgresClusterStop) now (cluster: JsonObject) =
        let annotation = PostgresHibernation.annotation cluster

        if PostgresHibernation.deploymentId cluster <> stop.DeploymentId then
            Keep
        elif not (isNull (annotation PostgresHibernation.FencedAtKey)) then
            // Somebody replaced or removed the fence, so only the key is left to remove.
            if
                not (PostgresHibernation.hasFenceOfPole cluster)
                || isOver now (annotation PostgresHibernation.FencedAtKey)
            then
                Lift
            else
                Keep
        elif
            isNull (annotation PostgresHibernation.Fence)
            && PostgresHibernation.stoppedGeneration cluster = Some stop.Generation
            && annotation PostgresHibernation.FencedGenerationKey <> string stop.Generation
            && waitsForHealthy cluster
        then
            Set
        else
            Keep

    let private hasLabels (pod: V1Pod) (selector: V1LabelSelector) =
        isNull selector
        || isNull selector.MatchLabels
        || selector.MatchLabels
           |> Seq.forall (fun label ->
               match pod.Metadata.Labels.TryGetValue label.Key with
               | true, value -> value = label.Value
               | false, _ -> false)

    let private isExact (selector: V1LabelSelector) =
        isNull selector
        || isNull selector.MatchExpressions
        || selector.MatchExpressions.Count = 0

    /// Only a rule that names other ports by number keeps PostgreSQL closed.
    let private canOpen (rule: V1NetworkPolicyIngressRule) =
        isNull rule.Ports
        || rule.Ports.Count = 0
        || rule.Ports
           |> Seq.exists (fun port ->
               isNull port.Port
               || port.EndPort.HasValue
               || port.Port.Value = Port
               || not (port.Port.Value |> Seq.forall Char.IsAsciiDigit))

    /// The instances and the operator use these two until the cluster has stopped.
    let private isOfTheCluster (stop: PostgresClusterStop) (policy: V1NetworkPolicy) =
        let label key =
            match policy.Metadata.Labels with
            | null -> null
            | labels ->
                match labels.TryGetValue key with
                | true, value -> value
                | false, _ -> null

        label PoleMetadataKeys.ResourceDeploymentId = stop.DeploymentId
        && (label PoleMetadataKeys.PolicyPurpose = PostgresIngressPolicyDefinitions.ReplicationPurpose
            || label PoleMetadataKeys.PolicyPurpose = PostgresIngressPolicyDefinitions.OperatorPurpose)

    /// Whether the rules in Kubernetes refuse a new session to this pod. What is unclear counts as open: the sessions would
    /// only come back after the fence.
    let private isClosed stop (policies: V1NetworkPolicy seq) (pod: V1Pod) =
        let isolated =
            policies
            |> Seq.exists (fun policy ->
                not (isNull policy.Spec.PolicyTypes)
                && policy.Spec.PolicyTypes.Contains "Ingress"
                && isExact policy.Spec.PodSelector
                && hasLabels pod policy.Spec.PodSelector)

        let opened =
            policies
            |> Seq.exists (fun policy ->
                not (isOfTheCluster stop policy)
                && hasLabels pod policy.Spec.PodSelector
                && not (isNull policy.Spec.Ingress)
                && policy.Spec.Ingress |> Seq.exists canOpen)

        isolated && not opened

    let private isNetworkClosed (kubernetes: IKubernetes) (stop: PostgresClusterStop) ct =
        task {
            let! pods =
                kubernetes.CoreV1.ListNamespacedPodAsync(
                    stop.NamespaceName,
                    labelSelector = $"{PoleMetadataKeys.ResourceDeploymentId}={stop.DeploymentId}",
                    cancellationToken = ct
                )

            let! policies =
                kubernetes.NetworkingV1.ListNamespacedNetworkPolicyAsync(stop.NamespaceName, cancellationToken = ct)

            return pods.Items.Count > 0 && pods.Items |> Seq.forall (isClosed stop policies.Items)
        }

    /// Sets or lifts the fence of one stopped cluster. Everything it needs to know is on the cluster, so a pass that fails
    /// is repeated by the next one. Both writes need the version that was read here: after a restore they are refused, and
    /// the new decision finds nothing to do.
    let rec advance (kubernetes: IKubernetes) (stop: PostgresClusterStop) (now: DateTimeOffset) attempt ct =
        task {
            let name = PostgresClusterKubernetesBuilder.buildResourceName stop.ClusterId

            try
                let! cluster = PostgresKubernetesApply.read kubernetes name stop.NamespaceName ct

                let write values =
                    PostgresKubernetesApply.annotate kubernetes stop.NamespaceName name cluster values ct

                match decide stop now cluster with
                | Keep -> return PostgresFenceOutcome.Unchanged
                | Lift ->
                    let! _ =
                        write
                            [ PostgresHibernation.FencedAtKey, null
                              if PostgresHibernation.hasFenceOfPole cluster then
                                  PostgresHibernation.Fence, null ]

                    return PostgresFenceOutcome.Lifted
                | Set ->
                    let! closed = isNetworkClosed kubernetes stop ct

                    if not closed then
                        return PostgresFenceOutcome.Unchanged
                    else
                        let! _ =
                            write
                                [ PostgresHibernation.Fence, PostgresHibernation.AllInstances
                                  PostgresHibernation.FencedAtKey, now.ToString("O", CultureInfo.InvariantCulture)
                                  PostgresHibernation.FencedGenerationKey, string stop.Generation ]

                        return PostgresFenceOutcome.Fenced
            with
            | :? HttpOperationException as error when PostgresKubernetesApply.isStatus HttpStatusCode.NotFound error ->
                return PostgresFenceOutcome.Unchanged
            | :? HttpOperationException as error when
                PostgresKubernetesApply.isStatus HttpStatusCode.Conflict error && attempt < 3
                ->
                // The operator writes the status of the cluster all the time.
                do! Task.Delay(TimeSpan.FromMilliseconds(float (50 * attempt)), (ct: CancellationToken))
                return! advance kubernetes stop now (attempt + 1) ct
        }
