// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The caller of a test that drives a recorded change without checking its record.</summary>
public static class TestAuditActors
{
    public const string UserId = "test-user";

    public static AuditActor User { get; } = new AuditUserActor(UserId, null);

    public static CurrentUser CurrentUser { get; } = new(UserId, null);
}
