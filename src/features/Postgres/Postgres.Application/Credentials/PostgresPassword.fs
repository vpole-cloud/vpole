// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Credentials

open System
open System.Text.Json
open System.Text.Json.Serialization
open Pole.Features.Postgres.Application.Common

/// The first password between a user's request and its encryption. It prints as redacted and cannot be serialized, and
/// only this project can reveal it. No outcome, event, audit record or Git plan may contain it.
[<Sealed; JsonConverter(typeof<PostgresPasswordRefusingConverter>)>]
type PostgresPassword(value: string) =
    member _.IsGiven = not (String.IsNullOrWhiteSpace value)

    /// The user name is stored in the same Secret, so it shares the limit.
    member _.IsStorable =
        isNull value
        || PostgresManagedSecret.totalValueBytes [ PostgresManagedSecret.administrator; value ]
        <= PostgresManagedSecret.maximumValueBytes

    member internal _.Reveal() = value

    override _.ToString() = "PostgresPassword([REDACTED])"

and PostgresPasswordRefusingConverter() =
    inherit JsonConverter<PostgresPassword>()

    let refused () = NotSupportedException "A PostgreSQL password cannot be serialized."

    override _.Read(_: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) : PostgresPassword = raise (refused ())
    override _.Write(_: Utf8JsonWriter, _: PostgresPassword, _: JsonSerializerOptions) = raise (refused ())
