// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/// F# operations with valid and invalid access declarations for the endpoint convention tests.
namespace Pole.Tests.FSharpFixtures

open Pole.Features.Core.Multitenancy
open Pole.Mediator

[<RequiresTenantPermission("test/fixtures.read")>]
type DeclaredFSharpRequest() =
    interface IMediatorRequest<string>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    member val TenantId = "" with get, set

type UndeclaredFSharpRequest() =
    interface IMediatorRequest<string>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    member val TenantId = "" with get, set

type PlatformFSharpRequest() =
    interface IMediatorRequest<string>
    interface IPlatformOperation
    member val Name = "" with get, set

[<RequiresTenantPermission("test/fixtures.read")>]
type MisplacedPermissionFSharpRequest() =
    interface IMediatorRequest<string>
    interface ISelfServiceOperation
    member val Name = "" with get, set
