// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Tests.Integration.Infrastructure;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>A user's change and deletion of an app that a test created with the same values.</summary>
internal static class FunctionAppWrites
{
    public static ConfigureFunctionApp Change(
        this IntegrationTestData data,
        string name,
        FunctionAppSpec spec,
        ImmutableHashSet<string>? tags = null) => new(data.TenantId, name, spec, tags ?? []);

    public static DeleteFunctionApp Deletion(this IntegrationTestData data, string name) => new(data.TenantId, name);
}
