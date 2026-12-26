// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Cli.Api;
using Pole.Cli.Authentication;

namespace Pole.Cli.Forwarding;

/// <summary>
///     Says why a local connection was closed before it reached the resource. A client that keeps retrying does not
///     repeat the same line.
/// </summary>
internal sealed class ConnectionFailureReport(
    CliConsole console,
    TimeProvider timeProvider
)
{
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(30);
    private readonly Lock gate = new();
    private string? lastMessage;
    private DateTimeOffset lastWrittenAt;

    public void Write(Exception error)
    {
        var message = error switch
        {
            CliLoginRequiredException => "The connection was closed: sign-in is required. Run 'pole login' and retry.",
            PrivateAccessRefusedException =>
                "The connection was refused: the resource or your access to it is not available now. Run 'pole forward' to see what you can reach.",
            _ => "The connection could not be opened. Check the server and the network, then retry.",
        };
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            if (message == lastMessage && now - lastWrittenAt < RepeatAfter)
                return;
            lastMessage = message;
            lastWrittenAt = now;
            console.Error.WriteLine(message);
        }
    }
}
