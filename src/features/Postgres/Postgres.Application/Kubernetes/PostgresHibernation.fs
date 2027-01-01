// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Kubernetes

open System
open System.Text.Json.Nodes
open Pole.Features.Core.Kubernetes

/// How vPole stops a deleted cluster and keeps its volumes. An administrator can hibernate a cluster too, so vPole marks
/// its own stop with the generation that asked for it, and starts only what it has stopped.
[<RequireQualifiedAccess>]
module PostgresHibernation =
    [<Literal>]
    let Annotation = "cnpg.io/hibernation"

    [<Literal>]
    let On = "on"

    [<Literal>]
    let Off = "off"

    /// Outside the metadata that an ordinary apply replaces, so a late one keeps it.
    let StoppedGenerationKey =
        "lifecycle." + PoleMetadataKeys.Prefix + "stopped-generation"

    /// The cluster was hibernated already when vPole stopped it, so a restore leaves it hibernated.
    let HibernatedBeforeKey =
        "lifecycle." + PoleMetadataKeys.Prefix + "hibernated-before-stop"

    /// A fence ends PostgreSQL in every instance and keeps the pods.
    [<Literal>]
    let Fence = "cnpg.io/fencedInstances"

    [<Literal>]
    let AllInstances = """["*"]"""

    /// The fence of vPole stands since this time. Without it, a fence belongs to somebody else.
    let FencedAtKey = "lifecycle." + PoleMetadataKeys.Prefix + "fenced-at"

    /// The generation of the stop that had its fence. It stays, so each stop gets only one.
    let FencedGenerationKey =
        "lifecycle." + PoleMetadataKeys.Prefix + "fenced-generation"

    let private metadata (cluster: JsonNode) (kind: string) (key: string) =
        [ "metadata"; kind; key ]
        |> List.fold
            (fun (parent: JsonNode) name ->
                match parent with
                | :? JsonObject as fields -> fields[name]
                | _ -> null)
            cluster
        |> fun node -> if isNull node then null else node.ToString()

    let private parsed (value: string) =
        match Int64.TryParse value with
        | true, generation -> Some generation
        | false, _ -> None

    /// The generation of the stop, when vPole has stopped the cluster and nothing has started it since.
    let stoppedGeneration (cluster: JsonNode) =
        if metadata cluster "annotations" Annotation = On then
            parsed (metadata cluster "annotations" StoppedGenerationKey)
        else
            None

    /// Its pods are gone or are going away because the database is deleted, so nothing of it is broken.
    let isStoppedByPole cluster = (stoppedGeneration cluster).IsSome

    let internal annotation (cluster: JsonNode) key = metadata cluster "annotations" key

    /// Whether the hibernation is of somebody else. A later stop of vPole keeps the note of the first one.
    let internal wasHibernatedBefore cluster =
        annotation cluster Annotation = On
        && (not (isStoppedByPole cluster) || not (isNull (annotation cluster HibernatedBeforeKey)))

    let internal hasFenceOfPole cluster =
        not (isNull (annotation cluster FencedAtKey))
        && annotation cluster Fence = AllInstances

    let internal appliedGeneration (cluster: JsonNode) =
        parsed (metadata cluster "labels" PoleMetadataKeys.DeploymentGeneration)

    let internal deploymentId (cluster: JsonNode) =
        metadata cluster "labels" PoleMetadataKeys.ResourceDeploymentId
