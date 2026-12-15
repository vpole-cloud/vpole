// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Search.Application.Common

open System
open System.Collections.Generic
open Pole.Features.Core.Multitenancy
open Pole.Features.Search.Contracts
open Pole.Workloads

/// The registered searchable types. Each must name a declared, resource-group-scoped read permission, which decides
/// in which groups a caller sees its documents.
type SearchSourceTypeRegistry(sourceTypes: IEnumerable<SearchSourceType>, permissions: TenantPermissionCatalog) =
    let registered =
        sourceTypes |> Seq.sortBy (fun value -> value.SortOrder, value.ApiName) |> Seq.toArray

    do
        registered
        |> Array.iter (fun sourceType ->
            if String.IsNullOrWhiteSpace(sourceType.ApiName) then
                invalidArg (nameof sourceTypes) "A search source API name is required.")

        registered
        |> Array.iter (fun sourceType ->
            if
                String.IsNullOrWhiteSpace(sourceType.ReadPermission)
                || permissions.ScopeOf(sourceType.ReadPermission) <> Nullable TenantPermissionScope.ResourceGroup
            then
                invalidArg
                    (nameof sourceTypes)
                    $"Search type '{sourceType.ResourceTypeId}' must name a declared resource-group read permission; '{sourceType.ReadPermission}' is not one.")

        registered
        |> Array.groupBy _.ResourceTypeId
        |> Array.tryFind (fun (_, values) -> values.Length > 1)
        |> Option.iter (fun (resourceTypeId, _) ->
            invalidArg (nameof sourceTypes) $"Search resource type '{resourceTypeId}' is registered more than once.")

        registered
        |> Array.groupBy (fun value -> value.ApiName.ToUpperInvariant())
        |> Array.tryFind (fun (_, values) -> values.Length > 1)
        |> Option.iter (fun (_, values) ->
            invalidArg (nameof sourceTypes) $"Search API type '{values[0].ApiName}' is registered more than once.")

    /// Every registered type, by sort order.
    member _.All = registered |> Array.toList

    member _.Resolve(resourceTypeId: ResourceTypeId) =
        registered |> Array.tryFind (fun value -> value.ResourceTypeId = resourceTypeId)

    member _.ResolveApiName(apiName: string) =
        registered
        |> Array.tryFind (fun value -> String.Equals(value.ApiName, apiName, StringComparison.OrdinalIgnoreCase))
