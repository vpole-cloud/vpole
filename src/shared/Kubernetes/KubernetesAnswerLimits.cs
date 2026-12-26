// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     Ends a call when the API server stops answering. The client library applies its token and its timeout only until
///     the headers arrive, and then reads the body without either.
/// </summary>
/// <remarks>
///     This handler reads the body itself, while it can still see the caller's token, so an answer is held in memory
///     until it is parsed. Watches and pod logs are passed on unread, because they may stay quiet for a long time.
///     Exec and port-forward use a separate WebSocket that never reaches a handler.
/// </remarks>
/// <param name="headers">How long the headers may take, including the connection.</param>
/// <param name="bodyProgress">
///     How long the body may bring no data. Its total time is not limited, so a slow list can finish.
/// </param>
public sealed class KubernetesAnswerLimits(
    TimeSpan headers,
    TimeSpan bodyProgress
) : DelegatingHandler
{
    private static readonly TimeSpan HeadersLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Shorter than the 30 s limits of several callers, so that they see a timeout of Kubernetes and not their own.
    /// </summary>
    private static readonly TimeSpan BodyProgressLimit = TimeSpan.FromSeconds(15);

    /// <summary>The handlers of every production client, in their order.</summary>
    public static DelegatingHandler[] CreateHandlers() =>
    [
        new KubernetesWatchHeaders(), new KubernetesAnswerLimits(HeadersLimit, BodyProgressLimit)
    ];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(headers);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, limit.Token);
            if (!StaysOpen(request.RequestUri, response))
                response.Content = await ReadAsync(response.Content, limit);
            return response;
        }
        catch (Exception exception)
        {
            // Also closes a stalled connection, so that the next call cannot get it from the pool.
            response?.Dispose();
            if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested &&
                limit.IsCancellationRequested)
                // The same type as other timeouts of HttpClient, which every caller treats as temporary.
                throw new TaskCanceledException(
                    "Kubernetes stopped answering.",
                    new TimeoutException("Kubernetes stopped answering.", exception),
                    limit.Token);
            // HttpContent reports a broken body in the same way when it reads one itself.
            if (exception is IOException)
                throw new HttpRequestException("The answer of Kubernetes was cut off.", exception);
            throw;
        }
    }

    private async Task<HttpContent> ReadAsync(HttpContent original, CancellationTokenSource limit)
    {
        using var received = original;
        using var body = new MemoryStream();
        await using (var stream = await received.ReadAsStreamAsync(limit.Token))
        {
            var chunk = new byte[16 * 1024];
            while (true)
            {
                limit.CancelAfter(bodyProgress);
                var read = await stream.ReadAsync(chunk, limit.Token);
                if (read == 0)
                    break;
                body.Write(chunk, 0, read);
            }
        }

        var content = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
        foreach (var header in received.Headers)
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return content;
    }

    /// <summary>An error answer to the same request is an ordinary body.</summary>
    private static bool StaysOpen(Uri? uri, HttpResponseMessage response) => response.StatusCode == HttpStatusCode.OK &&
        (KubernetesWatchHeaders.IsWatch(uri) || IsPodLog(uri));

    private static bool IsPodLog(Uri? uri) => uri?.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        [.., "pods", _, "log"];
}
