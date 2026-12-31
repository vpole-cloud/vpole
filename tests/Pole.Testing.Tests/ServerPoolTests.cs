// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class ServerPoolTests
{
    private readonly ConcurrentQueue<Server> _started = new();
    private readonly ConcurrentQueue<Server> _stopped = new();

    [Fact]
    public async Task A_returned_server_is_lent_again_and_a_used_one_is_not()
    {
        var pool = Pool();
        var first = await pool.RentAsync();
        var second = await pool.RentAsync();
        Assert.NotSame(first, second);

        pool.Return(first);

        Assert.Same(first, await pool.RentAsync());
        Assert.Equal(2, _started.Count);
        Assert.Empty(_stopped);
    }

    [Fact]
    public async Task Parallel_users_never_share_a_server()
    {
        var pool = Pool();
        using var slots = new SemaphoreSlim(4);

        await Task.WhenAll(
            Enumerable.Range(0, 200)
                .Select(async _ =>
                {
                    await slots.WaitAsync();
                    try
                    {
                        var server = await pool.RentAsync();
                        Assert.Equal(1, Interlocked.Increment(ref server.Users));
                        await Task.Yield();
                        Interlocked.Decrement(ref server.Users);
                        pool.Return(server);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }));

        Assert.InRange(_started.Count, 1, 4);
    }

    [Fact]
    public async Task A_discarded_server_is_stopped_and_never_lent_again()
    {
        var pool = Pool();
        var dirty = await pool.RentAsync();

        await pool.DiscardAsync(dirty);

        Assert.Same(dirty, Assert.Single(_stopped));
        Assert.NotSame(dirty, await pool.RentAsync());
        await pool.StopAllAsync();
        Assert.Equal(2, _stopped.Count);
    }

    [Fact]
    public async Task A_failed_start_leaves_nothing_in_the_pool()
    {
        var fail = true;
        var pool = new ServerPool<Server>(
            () => fail ? throw new InvalidOperationException("no container") : Task.FromResult(new Server()),
            Stop);
        await Assert.ThrowsAsync<InvalidOperationException>(pool.RentAsync);

        await pool.StopAllAsync();
        Assert.Empty(_stopped);

        fail = false;
        Assert.NotNull(await pool.RentAsync());
    }

    [Fact]
    public async Task The_end_stops_every_server_also_after_a_failed_stop()
    {
        var pool = new ServerPool<Server>(
            Start,
            server =>
            {
                _stopped.Enqueue(server);
                return server == _started.First()
                    ? Task.FromException(new InvalidOperationException("still running"))
                    : Task.CompletedTask;
            });
        var free = await pool.RentAsync();
        var used = await pool.RentAsync();
        pool.Return(free);

        await Assert.ThrowsAsync<InvalidOperationException>(pool.StopAllAsync);

        Assert.Equal(2, _stopped.Distinct().Count());
        Assert.Contains(used, _stopped);
    }

    [Fact]
    public async Task Only_the_current_user_can_give_a_server_back()
    {
        var pool = Pool();
        var server = await pool.RentAsync();
        pool.Return(server);

        Assert.Throws<InvalidOperationException>(() => pool.Return(server));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.DiscardAsync(server));
    }

    private ServerPool<Server> Pool() => new(Start, Stop);

    private Task<Server> Start()
    {
        var server = new Server();
        _started.Enqueue(server);
        return Task.FromResult(server);
    }

    private Task Stop(Server server)
    {
        _stopped.Enqueue(server);
        return Task.CompletedTask;
    }

    private sealed class Server
    {
        public int Users;
    }
}
