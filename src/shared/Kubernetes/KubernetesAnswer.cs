// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using k8s.Autorest;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     Tells a cluster that did not answer from one that refused. Without an answer, a check has learned nothing new
///     about the cluster.
/// </summary>
public static class KubernetesAnswer
{
    private const string UnrepairedRuleKey = "Pole.UnrepairedRule";

    /// <summary>
    ///     Whether the only reason of the failure is a missing answer: no connection, a connection that was cut off, a
    ///     timeout, or an API server that is overloaded or restarting. Everything else counts as an answer, also a
    ///     failure that is not listed here.
    /// </summary>
    /// <param name="exception">
    ///     The failure of a call. The caller first excludes a cancellation of its own, which looks like a timeout.
    /// </param>
    public static bool IsMissing(Exception exception) => !exception.Data.Contains(UnrepairedRuleKey) && exception switch
    {
        HttpOperationException http => http.Response?.StatusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        HttpRequestException or IOException => IsLostConnection(exception),
        OperationCanceledException => true,
        _ => false,
    };

    /// <summary>
    ///     Records that this check or an earlier one had already seen something wrong, such as a missing or different
    ///     network or pod security rule, when the call failed. Then it is no missing answer, whatever the call failed
    ///     with.
    /// </summary>
    /// <returns>Always false, so that an exception filter can call it and let the exception pass.</returns>
    public static bool MarkUnrepairedRule(Exception exception)
    {
        exception.Data[UnrepairedRuleKey] = true;
        return false;
    }

    private static bool IsLostConnection(Exception exception)
    {
        var lost = false;
        for (var current = exception; current is not null; current = current.InnerException)
            switch (current)
            {
                // A certificate that is not accepted. The cluster answered, but maybe not this cluster.
                case AuthenticationException:
                    return false;
                case HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } request:
                    if (!IsLostConnection(request.HttpRequestError))
                        return false;
                    lost |= request.HttpRequestError != HttpRequestError.SecureConnectionError;
                    break;
                case HttpIOException { HttpRequestError: not HttpRequestError.Unknown } answer:
                    if (!IsLostConnection(answer.HttpRequestError))
                        return false;
                    lost |= answer.HttpRequestError != HttpRequestError.SecureConnectionError;
                    break;
                case IOException or SocketException:
                    lost = true;
                    break;
            }

        return lost;
    }

    /// <summary>A failed TLS handshake is only a lost connection when an inner exception says so.</summary>
    private static bool IsLostConnection(HttpRequestError error) => error is HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded or HttpRequestError.SecureConnectionError;
}
