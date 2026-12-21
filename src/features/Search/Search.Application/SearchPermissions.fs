// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/// The permissions global search declares in the tenant permission catalog.
[<RequireQualifiedAccess>]
module Pole.Features.Search.Application.SearchPermissions

open Pole.Features.Core.Multitenancy

[<Literal>]
let Namespace = "pole/search"

/// Search the active tenant's indexed resources.
[<Literal>]
let Read = Namespace + ".read"

let Set =
    TenantPermissionSet(Namespace, [| TenantPermission(Read, TenantPermissionScope.AnyMember, TenantRole.Viewer) |])
