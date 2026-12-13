// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/// The permissions PostgreSQL clusters declare in the tenant permission catalog.
[<RequireQualifiedAccess>]
module Pole.Features.Postgres.Application.PostgresPermissions

open Pole.Features.Core.Multitenancy

[<Literal>]
let Namespace = "pole/postgres"

[<Literal>]
let Read = Namespace + ".read"

[<Literal>]
let Write = Namespace + ".write"

[<Literal>]
let Delete = Namespace + ".delete"

/// Reveals the administrator connection string.
[<Literal>]
let CredentialsRead = Namespace + ".credentials.read"

[<Literal>]
let CredentialsRotate = Namespace + ".credentials.rotate"

let Set =
    TenantPermissionSet(
        Namespace,
        [| TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer)
           TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member)
           TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member)
           TenantPermission(CredentialsRead, TenantPermissionScope.ResourceGroup, TenantRole.Admin)
           TenantPermission(CredentialsRotate, TenantPermissionScope.ResourceGroup, TenantRole.Admin) |]
    )
