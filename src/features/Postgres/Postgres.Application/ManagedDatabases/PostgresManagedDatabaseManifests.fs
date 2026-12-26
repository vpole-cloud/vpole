// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.ManagedDatabases

open System
open System.Collections.Generic
open System.Globalization
open k8s.Models
open Pole.Features.Core.Kubernetes
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts

[<RequireQualifiedAccess>]
module PostgresManagedDatabaseManifests =
    [<Literal>]
    let ClaimLabel = PoleMetadataKeys.Prefix + "postgres-database-claim-id"
    [<Literal>]
    let ClusterLabel = PoleMetadataKeys.Prefix + "postgres-cluster-id"
    [<Literal>]
    let RevisionAnnotation = PoleMetadataKeys.Prefix + "postgres-database-claim-revision"
    let resourceName (claim: PostgresManagedDatabase) = $"pole-db-{claim.Id}"
    let policyName (claim: PostgresManagedDatabase) = $"pole-pg-database-{claim.Id}"
    let egressPolicyName (claim: PostgresManagedDatabase) = $"pole-pg-database-egress-{claim.Id}"
    let clusterName (claim: PostgresManagedDatabase) = $"pg-{claim.ClusterId}"

    let labels (claim: PostgresManagedDatabase) =
        dict [ PoleMetadataKeys.TenantId, claim.TenantId
               PoleMetadataKeys.RuntimeCellId, claim.Target.RuntimeCellId
               PoleMetadataKeys.ResourceDeploymentId, claim.Target.DeploymentId
               ClusterLabel, claim.ClusterId
               ClaimLabel, claim.Id ]

    let podLabels (claim: PostgresManagedDatabase) =
        dict [ PoleMetadataKeys.TenantId, claim.TenantId
               PoleMetadataKeys.RuntimeCellId, claim.Target.RuntimeCellId
               PoleMetadataKeys.ResourceDeploymentId, claim.Target.DeploymentId ]

    let annotations (claim: PostgresManagedDatabase) =
        dict [ RevisionAnnotation, claim.Revision.ToString(CultureInfo.InvariantCulture) ]

    let private metadata (claim: PostgresManagedDatabase) clusterUid =
        {| name = resourceName claim
           ``namespace`` = claim.Target.KubernetesNamespace
           labels = labels claim
           annotations = annotations claim
           ownerReferences = [| {| apiVersion = "postgresql.cnpg.io/v1"; kind = "Cluster"
                                   name = clusterName claim; uid = clusterUid; blockOwnerDeletion = true |} |] |}

    let role (claim: PostgresManagedDatabase) credentialSecretName clusterUid =
        {| apiVersion = "postgresql.cnpg.io/v1"
           kind = "DatabaseRole"
           metadata = metadata claim clusterUid
           spec =
            {| cluster = {| name = clusterName claim |}
               name = claim.Username
               ensure = "present"
               login = true
               superuser = false
               createdb = false
               createrole = false
               replication = false
               bypassrls = false
               ``inherit`` = false
               inRoles = Array.empty<string>
               connectionLimit = -1
               passwordSecret = {| name = credentialSecretName |}
               databaseRoleReclaimPolicy = "delete" |} |}

    let database (claim: PostgresManagedDatabase) clusterUid =
        {| apiVersion = "postgresql.cnpg.io/v1"
           kind = "Database"
           metadata = metadata claim clusterUid
           spec =
            {| cluster = {| name = clusterName claim |}
               name = claim.Database
               owner = claim.Username
               ensure = "present"
               template = "template0"
               encoding = "UTF8"
               localeCollate = "C"
               localeCType = "C"
               databaseReclaimPolicy = "delete"
               schemas = [| {| name = "public"; owner = claim.Username; ensure = "present" |} |] |} |}

    let private sourceLabels (claim: PostgresManagedDatabase) (source: ResourceDeploymentRuntimePlacementDto) =
        dict [ PoleMetadataKeys.TenantId, claim.TenantId
               PoleMetadataKeys.RuntimeCellId, source.RuntimeCellId
               PoleMetadataKeys.ResourceDeploymentId, source.DeploymentId
               PoleMetadataKeys.ResourceId, claim.Owner.ResourceId
               "app.kubernetes.io/component", claim.Source.Component ]

    let private postgresPort () = ResizeArray [ V1NetworkPolicyPort(Protocol = "TCP", Port = IntOrString.op_Implicit(5432)) ]

    let networkPolicy (claim: PostgresManagedDatabase) (sources: ResourceDeploymentRuntimePlacementDto array) =
        let peers = ResizeArray<V1NetworkPolicyPeer>()
        for source in sources do
            peers.Add(V1NetworkPolicyPeer(
                NamespaceSelector = V1LabelSelector(MatchLabels = dict [
                    "kubernetes.io/metadata.name", source.KubernetesNamespace
                    PoleMetadataKeys.TenantId, claim.TenantId
                    PoleMetadataKeys.RuntimeCellId, source.RuntimeCellId ]),
                PodSelector = V1LabelSelector(MatchLabels = sourceLabels claim source)))
        let ingress = V1NetworkPolicyIngressRule(
            Ports = postgresPort (),
            FromProperty = peers)
        V1NetworkPolicy(
            ApiVersion = "networking.k8s.io/v1", Kind = "NetworkPolicy",
            Metadata = V1ObjectMeta(Name = policyName claim, NamespaceProperty = claim.Target.KubernetesNamespace,
                                   Labels = labels claim, Annotations = annotations claim),
            Spec = V1NetworkPolicySpec(
                PolicyTypes = ResizeArray [ "Ingress" ],
                PodSelector = V1LabelSelector(MatchLabels = podLabels claim),
                Ingress = ResizeArray [ ingress ]))

    /// Lets the source reach the cluster: its own namespace denies egress, so the ingress policy is not enough.
    let egressPolicy (claim: PostgresManagedDatabase) (source: ResourceDeploymentRuntimePlacementDto) =
        let cluster = V1NetworkPolicyPeer(
            NamespaceSelector = V1LabelSelector(MatchLabels = dict [
                "kubernetes.io/metadata.name", claim.Target.KubernetesNamespace
                PoleMetadataKeys.TenantId, claim.TenantId
                PoleMetadataKeys.RuntimeCellId, claim.Target.RuntimeCellId ]),
            PodSelector = V1LabelSelector(MatchLabels = podLabels claim))
        V1NetworkPolicy(
            ApiVersion = "networking.k8s.io/v1", Kind = "NetworkPolicy",
            Metadata = V1ObjectMeta(Name = egressPolicyName claim, NamespaceProperty = source.KubernetesNamespace,
                                   Labels = labels claim, Annotations = annotations claim),
            Spec = V1NetworkPolicySpec(
                PolicyTypes = ResizeArray [ "Egress" ],
                PodSelector = V1LabelSelector(MatchLabels = sourceLabels claim source),
                Egress = ResizeArray [ V1NetworkPolicyEgressRule(Ports = postgresPort (), To = ResizeArray [ cluster ]) ]))

    let owns (claim: PostgresManagedDatabase) kubernetesNamespace (metadata: V1ObjectMeta) =
        not (isNull metadata) && metadata.NamespaceProperty = kubernetesNamespace &&
        not (isNull metadata.Labels) &&
        (labels claim |> Seq.forall(fun (KeyValue(key, value)) ->
            match metadata.Labels.TryGetValue key with true, actual -> actual = value | _ -> false))
