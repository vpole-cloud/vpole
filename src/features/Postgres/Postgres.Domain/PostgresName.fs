// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Domain

open Pole.Workloads

/// The one name rule of a new PostgreSQL cluster: a technical name of at most 30 characters.
[<RequireQualifiedAccess>]
module PostgresName =
    [<Literal>]
    let MaximumLength = 30

    /// The rule as a sentence for the user.
    let Rule =
        "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase "
        + $"letters, digits and hyphens (maximum {MaximumLength} characters)."

    let IsValid (value: string) =
        ResourceTechnicalName.IsValid value && value.Length <= MaximumLength
