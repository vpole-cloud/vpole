// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.Threading.Tasks
open Microsoft.AspNetCore.Http

[<RequireQualifiedAccess>]
module internal PostgresRequestBody =
    /// ASP.NET does not see that an F# record is required, and passes null for a missing body.
    let require (body: 'body) (handle: unit -> Task<IResult>) =
        if isNull (box body) then
            Task.FromResult(
                Results.Problem(statusCode = StatusCodes.Status400BadRequest, title = "The request needs a body.")
            )
        else
            handle ()
