// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Pole.Server.Extensions;

/// <summary>
///     F# does not tell ASP.NET that a record cannot be null, so the generator calls its request body optional. An
///     F# endpoint that can do without a body says so with <c>option</c>.
/// </summary>
internal sealed class FSharpRequiredBodyTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (operation.RequestBody is OpenApiRequestBody body &&
            context.Description.ParameterDescriptions.Any(parameter =>
                parameter.Source == BindingSource.Body && IsFSharpRecord(parameter.Type)))
            body.Required = true;

        return Task.CompletedTask;
    }

    // FSharp.Core marks its own types, such as option, in the same way.
    private static bool IsFSharpRecord(Type? type) => type is not null && type.Namespace != "Microsoft.FSharp.Core" &&
        type.GetCustomAttributesData()
            .Any(attribute => attribute.AttributeType.FullName == "Microsoft.FSharp.Core.CompilationMappingAttribute");
}
