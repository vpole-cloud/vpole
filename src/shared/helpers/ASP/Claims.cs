// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.ASP.Helpers;

public static class Claims
{
    public const string UserId = "sub";
    public const string Email = "email";
    public const string Roles = "roles";

    /// <summary>The identity provider's session, shared by every token of one sign-in.</summary>
    public const string SessionId = "sid";
}
