// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Pole.Server.Extensions;

/// <summary>
/// System.Text.Json writes an F# <c>None</c> as <c>null</c>, but the OpenAPI generator describes an
/// F# option as its value alone. Allowing <c>null</c> keeps the document true to the wire format.
/// </summary>
internal sealed class FSharpOptionSchemaTransformer : IOpenApiSchemaTransformer
{
    private static readonly HashSet<string> OptionTypes =
    [
        "Microsoft.FSharp.Core.FSharpOption`1",
        "Microsoft.FSharp.Core.FSharpValueOption`1",
    ];

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        var type = context.JsonTypeInfo.Type;
        if (type.IsGenericType &&
            OptionTypes.Contains(type.GetGenericTypeDefinition().FullName!) &&
            schema.Type is { } valueType)
            schema.Type = valueType | JsonSchemaType.Null;

        return Task.CompletedTask;
    }
}
