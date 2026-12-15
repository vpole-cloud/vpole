// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Search.Application.Mongo

open System
open System.Text.RegularExpressions
open MongoDB.Bson
open MongoDB.Driver
open Pole.Features.Core.Multitenancy
open Pole.Features.Search.Application.Common
open Pole.Features.Search.Application.Projection
open Pole.Features.Search.Contracts
open Pole.Features.Search.Domain

[<RequireQualifiedAccess>]
module internal SearchProjectionFilters =
    let sourceByIdentity (identity: SearchProjectionIdentity) =
        Builders<SearchSourceDocument>.Filter
            .And(
                Builders<SearchSourceDocument>.Filter.Eq(_.TenantId, identity.TenantId),
                Builders<SearchSourceDocument>.Filter.Eq(_.ResourceTypeId, identity.ResourceTypeId.Value),
                Builders<SearchSourceDocument>.Filter.Eq(_.SourceId, identity.SourceId)
            )

    let documentsBySource (identity: SearchProjectionIdentity) =
        Builders<SearchDocument>.Filter
            .And(
                Builders<SearchDocument>.Filter.Eq(_.TenantId, identity.TenantId),
                Builders<SearchDocument>.Filter.Eq(_.ResourceTypeId, identity.ResourceTypeId.Value),
                Builders<SearchDocument>.Filter.Eq(_.SourceId, identity.SourceId)
            )

    let versionByIdentity (identity: SearchProjectionIdentity) =
        Builders<SearchProjectionVersionDocument>.Filter
            .And(
                Builders<SearchProjectionVersionDocument>.Filter.Eq(_.TenantId, identity.TenantId),
                Builders<SearchProjectionVersionDocument>.Filter.Eq(_.ResourceTypeId, identity.ResourceTypeId.Value),
                Builders<SearchProjectionVersionDocument>.Filter.Eq(_.SourceId, identity.SourceId)
            )

    let acceptsOperationalStatus (status: SearchOperationalStatusSnapshot) =
        let filter = Builders<SearchSourceDocument>.Filter

        filter.Or(
            filter.Exists((fun source -> source.OperationalStatus :> obj), false),
            filter.Eq(_.OperationalStatus, None),
            filter.Lt(_.OperationalStatus.Value.ResourceRevision, status.ResourceRevision),
            filter.And(
                filter.Eq(_.OperationalStatus.Value.ResourceRevision, status.ResourceRevision),
                filter.Lt(_.OperationalStatus.Value.ObservedGeneration, status.ObservedGeneration)
            ),
            filter.And(
                filter.Eq(_.OperationalStatus.Value.ResourceRevision, status.ResourceRevision),
                filter.Eq(_.OperationalStatus.Value.ObservedGeneration, status.ObservedGeneration),
                filter.Lte(_.OperationalStatus.Value.EventOccurredAtUtc, status.EventOccurredAtUtc)
            )
        )

    let sourceAcceptingOperationalStatus
        (identity: SearchProjectionIdentity)
        (status: SearchOperationalStatusSnapshot)
        =
        Builders<SearchSourceDocument>.Filter.And(sourceByIdentity identity, acceptsOperationalStatus status)

    /// <summary>
    ///     The documents of the covered types that the caller may read. Search documents store <c>ResourceGroupId</c>
    ///     as an F# option, so they cannot implement <c>IResourceGroupOwned</c> and use <c>ForReadScope</c>; this is
    ///     the one place that applies the same all/selected decision to them, per type. With all groups, every
    ///     document of the type matches, including one without a group. With selected groups, only documents in
    ///     those groups match, so an ungrouped or pending document never does, and an empty selection hides the type.
    ///     Types with the same selection share one condition; with nothing visible the filter matches nothing.
    ///     Every scope must belong to <paramref name="tenantId" />, and each type may appear only once.
    /// </summary>
    let readScope (tenantId: string) (types: SearchTypeScope list) =
        let filter = Builders<SearchSourceDocument>.Filter

        if String.IsNullOrWhiteSpace tenantId then
            invalidArg (nameof tenantId) "A search requires a tenant."

        types
        |> List.tryFind (fun scope -> scope.Scope.TenantId <> tenantId)
        |> Option.iter (fun scope ->
            invalidArg
                (nameof types)
                $"The read scope of search type '{scope.SourceType.ResourceTypeId}' belongs to another tenant.")

        types
        |> List.countBy _.SourceType.ResourceTypeId
        |> List.tryFind (fun (_, count) -> count > 1)
        |> Option.iter (fun (resourceTypeId, _) ->
            invalidArg (nameof types) $"Search type '{resourceTypeId}' has more than one read scope.")

        let typeIds (scopes: SearchTypeScope list) =
            scopes |> List.map _.SourceType.ResourceTypeId.Value |> List.distinct

        let selectedIds (scope: SearchTypeScope) =
            match scope.Scope.Groups.Value with
            | :? AllResourceGroups -> None
            | :? SelectedResourceGroups as selected -> Some(selected.Ids |> Seq.sort |> Seq.toList)
            | other -> invalidOp $"Unknown resource-group selection '{other}'."

        let branches =
            types
            |> List.groupBy selectedIds
            |> List.choose (fun (selection, scopes) ->
                let isType = filter.In(_.ResourceTypeId, typeIds scopes)

                match selection with
                | None -> Some isType
                | Some [] -> None
                | Some groupIds -> Some(filter.And(isType, filter.In(_.ResourceGroupId, groupIds |> List.map Some))))

        match branches with
        | [] -> filter.In(_.ResourceTypeId, List.empty<string>)
        | [ branch ] -> branch
        | branches -> filter.Or(branches)

    let sourceMatch (query: SearchQuery) =
        let filter = Builders<SearchSourceDocument>.Filter

        let regex =
            BsonRegularExpression($"^{Regex.Escape(SearchDocumentFactory.normalize query.Query)}")

        filter.And(
            filter.Eq(_.TenantId, query.TenantId),
            filter.ElemMatch(
                (fun source -> source.SearchKeys :> seq<SearchSourceKey>),
                Builders<SearchSourceKey>.Filter.Regex((fun key -> key.Value :> obj), regex)
            ),
            readScope query.TenantId query.Types
        )
