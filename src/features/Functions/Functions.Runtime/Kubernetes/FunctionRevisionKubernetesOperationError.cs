// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using k8s;
using k8s.Autorest;

namespace Pole.Features.Functions.Runtime.Kubernetes;

public sealed record FunctionRevisionKubernetesUnavailable(
    string Message
);

public sealed record FunctionRevisionGatewaySourceUnavailable(
    string Message
);

public sealed record FunctionRevisionSecretsUnavailable(
    string Message
);

public sealed record FunctionRevisionKubernetesOperationRejected(
    string Message
);

public sealed record FunctionRevisionKubernetesOperationInvalid(
    string Message
);

public union FunctionRevisionKubernetesOperationError(
    FunctionRevisionKubernetesUnavailable,
    FunctionRevisionGatewaySourceUnavailable,
    FunctionRevisionSecretsUnavailable,
    FunctionRevisionKubernetesOperationRejected,
    FunctionRevisionKubernetesOperationInvalid);

public static class FunctionRevisionKubernetesOperationErrorExtensions
{
    public static string Message(this FunctionRevisionKubernetesOperationError error) => error switch
    {
        FunctionRevisionKubernetesUnavailable unavailable => unavailable.Message,
        FunctionRevisionGatewaySourceUnavailable unavailable => unavailable.Message,
        FunctionRevisionSecretsUnavailable unavailable => unavailable.Message,
        FunctionRevisionKubernetesOperationRejected rejected => rejected.Message,
        FunctionRevisionKubernetesOperationInvalid invalid => invalid.Message,
    };
}

/// <summary>
///     Decides in one place which Kubernetes errors can pass on their own. The messages reach the API, so they contain
///     only our own text and the HTTP status: an exception can name hosts and quote the answer of the server.
/// </summary>
public static class FunctionRevisionKubernetesFailures
{
    /// <summary>Whether another attempt with the same revision can succeed.</summary>
    public static bool IsTemporary(this FunctionRevisionKubernetesOperationError error) => error switch
    {
        FunctionRevisionKubernetesUnavailable or FunctionRevisionGatewaySourceUnavailable
            or FunctionRevisionSecretsUnavailable => true,
        FunctionRevisionKubernetesOperationRejected or FunctionRevisionKubernetesOperationInvalid => false,
    };

    /// <summary>Whether the request got an error, no answer or an unusable one.</summary>
    public static bool IsKubernetesFailure(Exception exception) => exception is HttpOperationException
        or HttpRequestException or IOException or OperationCanceledException or TimeoutException or JsonException
        or KubernetesException;

    /// <param name="operation">What failed, for example "Unable to apply the Function revision".</param>
    /// <param name="exception">What the Kubernetes client threw.</param>
    public static FunctionRevisionKubernetesOperationError Classify(string operation, Exception exception) =>
        exception switch
        {
            HttpOperationException { Response: { } response } => IsTemporary(response.StatusCode)
                ? new FunctionRevisionKubernetesUnavailable(
                    $"{operation}: Kubernetes answered HTTP {(int)response.StatusCode}.")
                : new FunctionRevisionKubernetesOperationRejected(
                    $"{operation}: Kubernetes rejected the request with HTTP {(int)response.StatusCode}."),
            OperationCanceledException or TimeoutException => new FunctionRevisionKubernetesUnavailable(
                $"{operation}: Kubernetes did not answer in time."),
            HttpRequestException or IOException => new FunctionRevisionKubernetesUnavailable(
                $"{operation}: the connection to Kubernetes failed."),
            HttpOperationException or JsonException or KubernetesException => new FunctionRevisionKubernetesUnavailable(
                $"{operation}: Kubernetes gave an unusable answer."),
            _ => new FunctionRevisionKubernetesOperationRejected($"{operation}: unexpected error."),
        };

    // Another status means that Kubernetes understood and refused the object, so the same request fails again.
    private static bool IsTemporary(HttpStatusCode status) => status is HttpStatusCode.Unauthorized
        or HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict
        or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
}
