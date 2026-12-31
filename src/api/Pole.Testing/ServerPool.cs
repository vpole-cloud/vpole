// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Testing;

/// <summary>
/// Lends a started server to one user at a time, so a new user does not wait for a new container. A user returns a
/// server only when it is clean; otherwise the server is discarded and never lent again.
/// </summary>
public sealed class ServerPool<TServer>(
    Func<Task<TServer>> start,
    Func<TServer, Task> stop
)
    where TServer : class
{
    private readonly Stack<TServer> _free = [];
    private readonly Lock _lock = new();
    private readonly HashSet<TServer> _started = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TServer> _used = new(ReferenceEqualityComparer.Instance);

    public async Task<TServer> RentAsync()
    {
        lock (_lock)
        {
            if (_free.TryPop(out var free))
            {
                _used.Add(free);
                return free;
            }
        }

        // A start that fails leaves nothing in the pool.
        var server = await start();
        lock (_lock)
        {
            _started.Add(server);
            _used.Add(server);
        }

        return server;
    }

    public void Return(TServer server)
    {
        lock (_lock)
        {
            EndUse(server);
            _free.Push(server);
        }
    }

    public async Task DiscardAsync(TServer server)
    {
        lock (_lock)
        {
            EndUse(server);
            _started.Remove(server);
        }

        await stop(server);
    }

    /// <summary>Stops every server, also one that its user did not give back.</summary>
    public async Task StopAllAsync()
    {
        TServer[] servers;
        lock (_lock)
        {
            servers = [.. _started];
            _started.Clear();
            _used.Clear();
            _free.Clear();
        }

        // WhenAll waits for all of them, so one failed stop leaves no other server behind.
        await Task.WhenAll(servers.Select(stop));
    }

    private void EndUse(TServer server)
    {
        if (!_used.Remove(server))
            throw new InvalidOperationException("Only the current user of a server can give it back.");
    }
}
