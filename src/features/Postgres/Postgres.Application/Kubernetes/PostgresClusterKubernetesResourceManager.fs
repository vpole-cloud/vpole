// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Kubernetes

open System.Net
open System.Text.Json
open System.Text.Json.Nodes
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open k8s
open k8s.Autorest
open k8s.Models
open Pole.Features.Core.Kubernetes
open Pole.Features.Postgres.Domain
open Pole.Features.Postgres.Application.Common
open Pole.Features.Secrets.Contracts

[<RequireQualifiedAccess>]
type PostgresClusterApplyOutcome =
    | Applied
    /// A newer request has stopped the cluster, so this one changed nothing.
    | StoppedLater

[<RequireQualifiedAccess>]
type PostgresClusterStopOutcome =
    | Stopped
    /// A newer request has started the cluster, so this one did not stop it.
    | StartedLater
    | OwnedByAnother

type PostgresClusterStop =
    { ClusterId: string
      NamespaceName: string
      DeploymentId: string
      Generation: int64 }

type IPostgresClusterDeploymentManager =
    abstract member ApplyAsync:
        kubernetes: IKubernetes *
        cluster: PostgresCluster *
        projection: SecretProjectionReference *
        namespaceName: string *
        storageClassName: string *
        compute: KubernetesComputeConfiguration *
        metadata: PostgresResourceDeploymentMetadata *
        cancellationToken: CancellationToken ->
            Task<PostgresClusterApplyOutcome>

    /// Stops the pods and keeps everything else. The operator removes them later, and only from a healthy cluster.
    abstract member StopAsync:
        kubernetes: IKubernetes * stop: PostgresClusterStop * cancellationToken: CancellationToken ->
            Task<PostgresClusterStopOutcome>

    abstract member DeleteAsync:
        kubernetes: IKubernetes *
        clusterId: string *
        namespaceName: string *
        cancellationToken: CancellationToken ->
            Task

[<RequireQualifiedAccess>]
module internal PostgresKubernetesApply =
    let private isOwnedMetadataKey (key: string) =
        key = "app"
        || key = "component"
        || key.StartsWith(PoleMetadataKeys.Prefix, System.StringComparison.Ordinal)

    let private nativeIdentity (document: JsonObject) =
        let metadata = document["metadata"].AsObject()
        let identity = JsonObject()

        for key in [ "uid"; "generation"; "deletionTimestamp"; "ownerReferences" ] do
            if not (isNull metadata[key]) then
                identity[key] <- metadata[key].DeepClone()

        for kind in [ "labels"; "annotations" ] do
            let owned = JsonObject()

            if not (isNull metadata[kind]) then
                for KeyValue(key, value) in metadata[kind].AsObject() do
                    if isOwnedMetadataKey key then
                        owned[key] <- if isNull value then null else value.DeepClone()

            identity[kind] <- owned

        identity

    let private replacementDocument manifest (current: JsonObject) =
        let replacement = JsonSerializer.SerializeToNode(manifest).AsObject()
        let desiredMetadata = replacement["metadata"].AsObject()
        let currentMetadata = current["metadata"].AsObject()
        // Pole owns its labels/annotations; preserve controller-owned metadata and lifecycle fields.
        for kind in [ "labels"; "annotations" ] do
            let merged = JsonObject()

            if not (isNull currentMetadata[kind]) then
                for KeyValue(key, value) in currentMetadata[kind].AsObject() do
                    if not (isOwnedMetadataKey key) then
                        merged[key] <- if isNull value then null else value.DeepClone()

            if not (isNull desiredMetadata[kind]) then
                for KeyValue(key, value) in desiredMetadata[kind].AsObject() do
                    merged[key] <- if isNull value then null else value.DeepClone()

            desiredMetadata[kind] <- merged

        for key in [ "finalizers"; "ownerReferences" ] do
            if isNull desiredMetadata[key] && not (isNull currentMetadata[key]) then
                desiredMetadata[key] <- currentMetadata[key].DeepClone()

        // Backup policy reconciliation owns the CNPG-I plugins independently of compute and storage.
        let plugins = current["spec"]["plugins"]
        if not (isNull plugins) then
            replacement["spec"]["plugins"] <- plugins.DeepClone()

        if not (isNull desiredMetadata["annotations"]) then
            let annotations = desiredMetadata["annotations"].AsObject()

            if
                PostgresHibernation.isStoppedByPole current
                && not (PostgresHibernation.wasHibernatedBefore current)
            then
                annotations[PostgresHibernation.Annotation] <- JsonValue.Create PostgresHibernation.Off

            annotations.Remove PostgresHibernation.StoppedGenerationKey |> ignore
            annotations.Remove PostgresHibernation.HibernatedBeforeKey |> ignore

            if PostgresHibernation.hasFenceOfPole current then
                annotations.Remove PostgresHibernation.Fence |> ignore

            annotations.Remove PostgresHibernation.FencedAtKey |> ignore
            annotations.Remove PostgresHibernation.FencedGenerationKey |> ignore

        desiredMetadata["resourceVersion"] <- currentMetadata["resourceVersion"].DeepClone()
        replacement

    let read (kubernetes: IKubernetes) clusterId namespaceName cancellationToken =
        task {
            let! existing =
                kubernetes.CustomObjects.GetNamespacedCustomObjectAsync(
                    group = "postgresql.cnpg.io",
                    version = "v1",
                    namespaceParameter = namespaceName,
                    plural = "clusters",
                    name = clusterId,
                    cancellationToken = cancellationToken
                )

            return JsonSerializer.SerializeToNode(existing).AsObject()
        }

    let isStatus status (error: HttpOperationException) =
        not (isNull error.Response) && error.Response.StatusCode = status

    let customObject
        (kubernetes: IKubernetes)
        manifest
        clusterId
        namespaceName
        generation
        (cancellationToken: CancellationToken)
        =
        let rec replace attempt (baseline: JsonObject option) (conflict: HttpOperationException option) =
            task {
                cancellationToken.ThrowIfCancellationRequested()

                let! current = read kubernetes clusterId namespaceName cancellationToken
                let currentMetadata = current["metadata"].AsObject()
                let uid = currentMetadata["uid"]

                if isNull uid || System.String.IsNullOrWhiteSpace(uid.GetValue<string>()) then
                    invalidOp "PostgreSQL native identity is unavailable."

                match baseline, conflict with
                | Some original, Some error when
                    not (
                        JsonNode.DeepEquals(current["spec"], original["spec"])
                        && JsonNode.DeepEquals(nativeIdentity current, nativeIdentity original)
                    )
                    ->
                    // Rebase only over status/controller changes, never over another writer's intent.
                    ExceptionDispatchInfo.Capture(error).Throw()
                | _ -> ()

                try
                    match PostgresHibernation.stoppedGeneration current with
                    | Some stopped when stopped > generation -> return PostgresClusterApplyOutcome.StoppedLater
                    | _ ->
                        let! _ =
                            kubernetes.CustomObjects.ReplaceNamespacedCustomObjectAsync(
                                replacementDocument manifest current,
                                group = "postgresql.cnpg.io",
                                version = "v1",
                                namespaceParameter = namespaceName,
                                plural = "clusters",
                                name = clusterId,
                                cancellationToken = cancellationToken
                            )

                        return PostgresClusterApplyOutcome.Applied
                with :? HttpOperationException as ex when
                    not (isNull ex.Response)
                    && ex.Response.StatusCode = HttpStatusCode.Conflict
                    && attempt < 3 ->
                    do! Task.Delay(System.TimeSpan.FromMilliseconds(float (50 * attempt)), cancellationToken)
                    return! replace (attempt + 1) (Some(defaultArg baseline current)) (Some ex)
            }

        task {
            try
                let! _ =
                    kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
                        manifest,
                        group = "postgresql.cnpg.io",
                        version = "v1",
                        namespaceParameter = namespaceName,
                        plural = "clusters",
                        cancellationToken = cancellationToken
                    )

                return PostgresClusterApplyOutcome.Applied
            with :? HttpOperationException as ex when
                not (isNull ex.Response) && ex.Response.StatusCode = HttpStatusCode.Conflict ->
                return! replace 1 None None
        }

    /// A null value removes the annotation. With the resource version, the cluster refuses the write when the object
    /// changed after the read.
    let annotate (kubernetes: IKubernetes) namespaceName name (current: JsonObject) (values: (string * string) list) ct =
        let annotations = dict values
        let metadata = current["metadata"].AsObject()
        let resourceVersion = metadata["resourceVersion"].GetValue<string>()

        let body =
            JsonSerializer.Serialize(
                {| metadata =
                    {| resourceVersion = resourceVersion
                       annotations = annotations |} |}
            )

        kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
            V1Patch(body, V1Patch.PatchType.MergePatch),
            group = "postgresql.cnpg.io",
            version = "v1",
            namespaceParameter = namespaceName,
            plural = "clusters",
            name = name,
            cancellationToken = ct
        )

    /// The operator writes the status of the cluster all the time, so a conflict is read and decided again.
    let rec stop (kubernetes: IKubernetes) (request: PostgresClusterStop) name attempt (ct: CancellationToken) =
        task {
            try
                let! current = read kubernetes name request.NamespaceName ct
                let stopped = PostgresHibernation.stoppedGeneration current

                if PostgresHibernation.deploymentId current <> request.DeploymentId then
                    return PostgresClusterStopOutcome.OwnedByAnother
                elif stopped |> Option.exists (fun generation -> generation >= request.Generation) then
                    return PostgresClusterStopOutcome.Stopped
                elif
                    PostgresHibernation.appliedGeneration current
                    |> Option.exists (fun generation -> generation > request.Generation)
                then
                    return PostgresClusterStopOutcome.StartedLater
                else
                    let! _ =
                        annotate
                            kubernetes
                            request.NamespaceName
                            name
                            current
                            [ PostgresHibernation.Annotation, PostgresHibernation.On
                              PostgresHibernation.StoppedGenerationKey, string request.Generation
                              PostgresHibernation.HibernatedBeforeKey,
                              if PostgresHibernation.wasHibernatedBefore current then
                                  "true"
                              else
                                  null ]
                            ct

                    return PostgresClusterStopOutcome.Stopped
            with
            | :? HttpOperationException as error when isStatus HttpStatusCode.NotFound error ->
                return PostgresClusterStopOutcome.Stopped
            | :? HttpOperationException as error when isStatus HttpStatusCode.Conflict error && attempt < 3 ->
                do! Task.Delay(System.TimeSpan.FromMilliseconds(float (50 * attempt)), ct)
                return! stop kubernetes request name (attempt + 1) ct
        }

type PostgresClusterDeploymentManager(settings: PostgresSettings) =

    interface IPostgresClusterDeploymentManager with
        member _.ApplyAsync
            (kubernetes, cluster, projection, namespaceName, storageClassName, compute, metadata, cancellationToken)
            =
            task {
                cluster.EnsureConfigured()

                return!
                    PostgresKubernetesApply.customObject
                        kubernetes
                        (PostgresClusterKubernetesBuilder.buildCluster
                            cluster
                            projection
                            namespaceName
                            storageClassName
                            compute
                            metadata
                            settings)
                        (PostgresClusterKubernetesBuilder.buildResourceName cluster.Id)
                        namespaceName
                        metadata.Generation
                        cancellationToken
            }

        member _.StopAsync(kubernetes, stop, cancellationToken) =
            PostgresKubernetesApply.stop
                kubernetes
                stop
                (PostgresClusterKubernetesBuilder.buildResourceName stop.ClusterId)
                1
                cancellationToken

        member _.DeleteAsync(kubernetes, clusterId, namespaceName, cancellationToken) =
            task {
                let kubernetesName = PostgresClusterKubernetesBuilder.buildResourceName clusterId

                do!
                    KubernetesExtensions.DeleteIfExistsAsync(fun () ->
                        kubernetes.CustomObjects.DeleteNamespacedCustomObjectAsync(
                            group = "postgresql.cnpg.io",
                            version = "v1",
                            namespaceParameter = namespaceName,
                            plural = "clusters",
                            name = kubernetesName,
                            cancellationToken = cancellationToken
                        ))

            }
