// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.ManagedDatabases

open System.Threading
open MongoDB.Driver
open Pole.Features.Core.Multitenancy
open Pole.Features.ResourceGroups.Contracts
open Pole.Workloads

type PostgresManagedDatabaseOwnerSummary =
    { ResourceType: string
      ResourceId: string
      Name: string }

type PostgresManagedDatabaseOwners =
    { Visible: PostgresManagedDatabaseOwnerSummary array
      HiddenCount: int }

/// Tells a user what keeps a cluster. A resource that they may not read is only counted.
type DescribePostgresManagedDatabaseOwners
    (
        guard: PostgresManagedDatabaseGuard,
        loadResources: LoadRegisteredResources,
        resourceTypes: ResourceGroupLocators,
        permissions: ITenantPermissionEvaluator
    ) =

    let isReadable (resource: RegisteredResource) =
        match resourceTypes.FindNamed resource.ResourceTypeId.Value with
        | null -> false
        | registration -> permissions.Has(registration.Named.ReadPermission, resource.ResourceGroupId)

    member _.InvokeAsync(tenantId, clusterId, session: IClientSessionHandle, ct: CancellationToken) =
        task {
            let! owners = guard.LiveOwnersAsync(tenantId, clusterId, session, ct)

            let identities =
                owners
                |> Array.map (fun owner ->
                    RegisteredResourceIdentity(ResourceTypeId.Create owner.ResourceType, owner.ResourceId))

            let! registered = loadResources.Invoke(LoadRegisteredResourcesRequest(tenantId, identities), ct)

            let visible =
                registered
                |> Seq.filter isReadable
                |> Seq.map (fun resource ->
                    { ResourceType = resource.ResourceTypeId.Value
                      ResourceId = resource.ResourceId
                      Name = resource.DisplayName })
                |> Seq.sortBy _.Name
                |> Seq.toArray

            return
                { Visible = visible
                  HiddenCount = owners.Length - visible.Length }
        }
