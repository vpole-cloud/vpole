// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Search.Application.Common

open System
open FluentValidation
open Microsoft.AspNetCore.Mvc
open MongoDB.Bson.Serialization.Attributes
open Pole.Features.Request
open Pole.Features.Search.Application
open Pole.Features.Search.Contracts
open Pole.Features.Search.Domain
open Pole.Mediator

type SearchOperationalStatusDto =
    { Status: string
      FailureCode: string option }

type SearchHitDto =
    { ResourceTypeId: string
      SourceType: string
      SourceId: string
      Title: string
      ResourceGroupId: string option
      ResourceGroupName: string option
      OperationalStatus: SearchOperationalStatusDto option }

/// What the caller may see of one searchable type: the groups whose role grants the type's read permission.
type SearchTypeScope =
    { SourceType: SearchSourceType
      Scope: Pole.Features.Core.Multitenancy.TenantReadScope }

/// A user-facing search. <c>Types</c> lists every type the search covers, once, each with its own read scope in
/// <c>TenantId</c>: the requested types, or every registered type when none is requested.
type SearchQuery =
    { Query: string
      TenantId: string
      PageNumber: int
      PageSize: int
      Types: SearchTypeScope list }

type SearchFacetCount =
    { [<BsonElement("value")>]
      Value: int64 }

type SearchFacetResult =
    { [<BsonElement("items")>]
      Items: SearchSourceDocument array
      [<BsonElement("totalCount")>]
      TotalCount: SearchFacetCount array }

type SearchMatchedFields =
    { [<BsonElement("MatchedKeys")>]
      MatchedKeys: SearchSourceKey array
      [<BsonElement("BestWeight")>]
      BestWeight: int }

type SearchDocumentSet =
    { SourceType: SearchSourceType
      TenantId: string
      SourceId: string
      Title: string
      ResourceGroupId: string option
      ResourceGroupName: string option
      ResourceRevision: int64
      Documents: SearchDocument list }

type GetSearchOutcome = SearchPage of PaginatedResponse<SearchHitDto>

[<Pole.Features.Core.Multitenancy.RequiresTenantPermission(SearchPermissions.Read)>]
type GetSearchRequest() =
    interface IMediatorRequest<GetSearchOutcome>

    interface Pole.Features.Core.Multitenancy.ITenantOperation with
        member this.TenantId = this.TenantId

    [<Pole.ASP.Helpers.FromTenantHeader>]
    member val TenantId = "" with get, set

    [<FromQuery>]
    member val Query = "" with get, set

    [<FromQuery>]
    member val Types: string array = [||] with get, set

    [<FromQuery>]
    member val PageNumber = 1 with get, set

    [<FromQuery>]
    member val PageSize = 10 with get, set

type GetSearchRequestValidator(sourceTypes: SearchSourceTypeRegistry) =
    inherit AbstractValidator<GetSearchRequest>()

    do
        base
            .RuleFor(_.Query)
            .NotEmpty()
            .Must(fun value -> not (String.IsNullOrWhiteSpace(value)))
            .WithMessage("Query is required.")
        |> ignore

        base
            .RuleFor(_.Types)
            .Must(fun values ->
                isNull values
                || values |> Array.forall (fun value -> sourceTypes.ResolveApiName(value).IsSome))
            .WithMessage("Types contains an invalid value.")
        |> ignore

        base.RuleFor(_.PageNumber).GreaterThan(0) |> ignore
        base.RuleFor(_.PageSize).InclusiveBetween(1, 100) |> ignore

        base
            .RuleFor(fun request -> request)
            .Must(fun request ->
                request.PageNumber <= 0
                || request.PageSize <= 0
                || int64 (request.PageNumber - 1) * int64 request.PageSize <= int64 Int32.MaxValue)
            .WithMessage("The requested page offset is too large.")
        |> ignore

[<RequireQualifiedAccess>]
module SearchQuery =
    /// <summary>
    ///     The search a request asks for, in the read scope <paramref name="readScopeFor" /> gives each covered type.
    ///     The filter rejects a scope of another tenant and a type listed twice.
    /// </summary>
    [<CompiledName("FromRequest")>]
    let ofRequest
        (sourceTypes: SearchSourceTypeRegistry)
        (readScopeFor: SearchSourceType -> Pole.Features.Core.Multitenancy.TenantReadScope)
        (request: GetSearchRequest)
        =
        let requested =
            (if isNull request.Types then [||] else request.Types)
            |> Array.toList
            |> List.choose (fun value -> sourceTypes.ResolveApiName(value))
            |> List.distinct

        let covered = if List.isEmpty requested then sourceTypes.All else requested

        let types =
            covered
            |> List.map (fun sourceType ->
                { SourceType = sourceType
                  Scope = readScopeFor sourceType })

        { Query = request.Query
          TenantId = request.TenantId
          PageNumber = request.PageNumber
          PageSize = request.PageSize
          Types = types }
