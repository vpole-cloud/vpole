// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.ManagedDatabases

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Threading
open MongoDB.Bson
open MongoDB.Driver
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Contracts
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Workloads

[<RequireQualifiedAccess>]
module PostgresDatabaseIdentity =
    let reference (claim: PostgresManagedDatabase) =
        PostgresManagedDatabaseReference(claim.Id, claim.ClusterId, claim.Database, claim.Username)

    let credentialOwner (claim: PostgresManagedDatabase) =
        ManagedSecretOwner(PostgresResourceDeployment.ResourceType.Value, claim.ClusterId, $"database:{claim.Id}")

    let ownerFilter (tenant: string) (owner: PostgresManagedDatabaseOwner) =
        PostgresDatabaseFilters.owner tenant (ResourceTypeId.Create(owner.ResourceType).Value) owner.ResourceId


type private ClaimParticipants =
    { Cluster: PostgresCluster
      Postgres: ResourceDeploymentPlanningSnapshot
      Source: ResourceDeploymentPlanningSnapshot
      Target: ResourceDeploymentConnectionPlacement }


type MongoClaimPostgresManagedDatabase
    (clusters: IMongoCollection<PostgresCluster>, claims: IMongoCollection<PostgresManagedDatabase>,
     loadPlanning: LoadResourceDeploymentPlanningSnapshot, fencePlanning: FenceResourceDeploymentPlanningSnapshot,
     loadPlacements: LoadResourceDeploymentConnectionPlacements, admitScope: AdmitResourceScopeReference,
     fenceResource: FenceRegisteredResource, prepareSecret: PrepareManagedSecret, createSecret: CreateBoundManagedSecret,
     clock: TimeProvider) =

    let changed () = ClaimPostgresManagedDatabaseOutcome(PostgresManagedDatabaseChanged())

    let ineligible reason = ClaimPostgresManagedDatabaseOutcome(PostgresManagedDatabaseIneligible(reason))

    let validate (request: ClaimPostgresManagedDatabaseRequest) session =
        PostgresPersistenceGuards.transaction session "Managed PostgreSQL database admission"
        PostgresPersistenceGuards.identity request.TenantId request.PostgresClusterId
        if not (ObjectId.TryParse(request.Owner.ResourceId) |> fst) ||
           String.IsNullOrWhiteSpace request.SourceComponent || request.SourceComponent.Length > 63 ||
           not (System.Text.RegularExpressions.Regex.IsMatch(request.SourceComponent, "^[a-z0-9][a-z0-9_.-]*$")) then
            invalidArg "request" "A stable consumer identity and exact workload component are required."

    /// A repeated claim for the same consumer is idempotent only when every placement fact still matches.
    let repeated (request: ClaimPostgresManagedDatabaseRequest) (previous: PostgresManagedDatabase) =
        if previous.IsActive && previous.ClusterId = request.PostgresClusterId &&
           previous.Source.ResourceGroupId = request.Placement.ResourceGroupId &&
           previous.Source.IsolationScopeId = request.Placement.IsolationScopeId &&
           previous.Source.DeploymentTargetId = request.Placement.DeploymentTargetId &&
           previous.Source.Component = request.SourceComponent then
            ClaimPostgresManagedDatabaseOutcome(PostgresDatabaseIdentity.reference previous)
        else changed ()

    let loadCluster (request: ClaimPostgresManagedDatabaseRequest) session ct =
        task {
            let! cluster = clusters.Find(session, PostgresFilters.byId request.TenantId request.PostgresClusterId).FirstOrDefaultAsync(ct)
            if isNull (box cluster) || not (cluster.Lifecycle :? ActivePostgresClusterLifecycle) || cluster.IsPrepared then
                return Error(ClaimPostgresManagedDatabaseOutcome(PostgresManagedDatabaseUnavailable()))
            elif cluster.Spec.ReplicationMode <> PostgresReplicationMode.SynchronousHa || cluster.Spec.Instances < 3 then
                return Error(ineligible PostgresManagedDatabaseIneligibility.SynchronousHaRequired)
            else
                return Ok cluster
        }

    /// Both deployments must be active, single-placement and on the same target as the requested consumer.
    let resolveParticipants (request: ClaimPostgresManagedDatabaseRequest) consumerType (cluster: PostgresCluster) session ct =
        task {
            let! pgPlanning = loadPlanning.Invoke(ResourceDeploymentPlanningRequest(request.TenantId, PostgresResourceDeployment.ResourceType, cluster.Id), session, ct)
            let! sourcePlanning = loadPlanning.Invoke(ResourceDeploymentPlanningRequest(request.TenantId, consumerType, request.Owner.ResourceId), session, ct)
            let! pgPlacement = loadPlacements.Invoke(LoadResourceDeploymentConnectionPlacementsRequest(request.TenantId, PostgresResourceDeployment.ResourceType, cluster.Id), session, ct)
            match pgPlanning.Value, sourcePlanning.Value with
            | (:? ResourceDeploymentPlanningSnapshot as pg), (:? ResourceDeploymentPlanningSnapshot as source)
                when pg.Items.Count = 1 && source.Items.Count = 1 && pgPlacement.Count = 1 &&
                     pg.Items[0].State = ResourceDeploymentPlanningState.Active &&
                     source.Items[0].State = ResourceDeploymentPlanningState.Active && not pgPlacement[0].DeletionRequested &&
                     source.Items[0].ResourceGroupId = request.Placement.ResourceGroupId &&
                     source.Items[0].IsolationScopeId = request.Placement.IsolationScopeId ->
                let target = pgPlacement[0]
                if target.DeploymentTargetId <> request.Placement.DeploymentTargetId ||
                   source.Items[0].DeploymentTargetId <> target.DeploymentTargetId then
                    return Error(ineligible PostgresManagedDatabaseIneligibility.DeploymentTargetMismatch)
                else
                    return Ok { Cluster = cluster; Postgres = pg; Source = source; Target = target }
            | _ ->
                return Error(ineligible PostgresManagedDatabaseIneligibility.ConsumerPlacementUnavailable)
        }

    /// Fences the scope reference, both planning snapshots and the consumer registration in this transaction.
    let fenceParticipants (request: ClaimPostgresManagedDatabaseRequest) consumerType (participants: ClaimParticipants) session ct =
        task {
            let! scope = admitScope.Invoke(AdmitResourceScopeReferenceRequest(
                request.TenantId, request.Placement.ResourceGroupId, request.Placement.IsolationScopeId,
                ResourceScopeConsumerReference(consumerType, request.Owner.ResourceId)), session, ct)
            let! sourceFence = fencePlanning.Invoke(participants.Source, session, ct)
            let! pgFence = fencePlanning.Invoke(participants.Postgres, session, ct)
            let! owner = fenceResource.Invoke(FenceRegisteredResourceRequest(request.TenantId, consumerType, request.Owner.ResourceId), session, ct)
            return
                not (scope.Value :? ResourceScopeReferenceUnavailable) &&
                sourceFence.Value :? ResourceDeploymentPlanningFenced &&
                pgFence.Value :? ResourceDeploymentPlanningFenced && not (isNull owner)
        }

    let newClaim (request: ClaimPostgresManagedDatabaseRequest) (consumerType: ResourceTypeId) (participants: ClaimParticipants) =
        let target = participants.Target
        PostgresManagedDatabase.Create(
            request.TenantId, participants.Cluster.Id,
            { ResourceType = consumerType.Value; ResourceId = request.Owner.ResourceId },
            { ResourceGroupId = request.Placement.ResourceGroupId; IsolationScopeId = request.Placement.IsolationScopeId;
              DeploymentTargetId = target.DeploymentTargetId; Component = request.SourceComponent },
            { DeploymentId = target.DeploymentId; DeploymentTargetId = target.DeploymentTargetId;
              RuntimeCellId = target.RuntimeCellId; KubernetesNamespace = target.KubernetesNamespace },
            ObjectId.GenerateNewId().ToString(), clock.GetUtcNow().UtcDateTime)

    let prepareCredential (claim: PostgresManagedDatabase) ct =
        let values = Dictionary<string, string>()
        values["username"] <- claim.Username
        values["password"] <- Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))
        prepareSecret.Invoke(PrepareManagedSecretRequest(
            claim.TenantId, claim.CredentialId, PostgresDatabaseIdentity.credentialOwner claim,
            $"pg-db-{claim.Id}-credentials", 1L, values, ManagedSecretKubernetesType.BasicAuthentication,
            ManagedSecretSharingPolicy.OwnerOnly), ct)

    /// Advances the cluster planning fence, binds the credential and inserts the claim atomically.
    let persist (participants: ClaimParticipants) (claim: PostgresManagedDatabase) credential session ct =
        task {
            let cluster = participants.Cluster
            let! fenced = clusters.UpdateOneAsync(session, PostgresFilters.activeAtRevision cluster,
                            Builders<PostgresCluster>.Update.Inc((fun item -> item.PlanningFence), 1L), cancellationToken = ct)
            if fenced.ModifiedCount <> 1L then
                return changed ()
            else
                let! secret = createSecret.Invoke(CreateBoundManagedSecretRequest(
                    credential, cluster.ResourceGroupId, participants.Postgres.Items[0].IsolationScopeId,
                    participants.Target.DeploymentId), session, ct)
                if not (secret.Value :? ManagedSecretMutationSucceeded) then
                    return changed ()
                else
                    try
                        do! claims.InsertOneAsync(session, claim, cancellationToken = ct)
                        return ClaimPostgresManagedDatabaseOutcome(PostgresDatabaseIdentity.reference claim)
                    with :? MongoWriteException as error when error.WriteError.Category = ServerErrorCategory.DuplicateKey ->
                        return changed ()
        }

    let claimNew (request: ClaimPostgresManagedDatabaseRequest) consumerType session ct =
        task {
            match! loadCluster request session ct with
            | Error rejected -> return rejected
            | Ok cluster ->
                match! resolveParticipants request consumerType cluster session ct with
                | Error rejected -> return rejected
                | Ok participants ->
                    let! fenced = fenceParticipants request consumerType participants session ct
                    if not fenced then
                        return changed ()
                    else
                        let claim = newClaim request consumerType participants
                        let! prepared = prepareCredential claim ct
                        match prepared.Value with
                        | :? ManagedSecretEncryptionUnavailable ->
                            return ClaimPostgresManagedDatabaseOutcome(PostgresManagedDatabaseProtectionUnavailable())
                        | :? PreparedManagedSecret as credential -> return! persist participants claim credential session ct
                        | _ -> return invalidOp "Unknown managed credential preparation outcome."
        }

    member _.InvokeAsync(request: ClaimPostgresManagedDatabaseRequest, session: IClientSessionHandle, ct: CancellationToken) =
        task {
            validate request session
            let consumerType = ResourceTypeId.Create(request.Owner.ResourceType)
            let! previous = claims.Find(session, PostgresDatabaseIdentity.ownerFilter request.TenantId request.Owner).FirstOrDefaultAsync(ct)
            if not (isNull (box previous)) then
                return repeated request previous
            else
                return! claimNew request consumerType session ct
        }
