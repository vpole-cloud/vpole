// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;

namespace Pole.Features.PrivateAccess.Tests;

/// <summary>
///     Loopback ports that a test must know before its servers start. Each is held from its choice on, and its server gets
///     the same socket, so no other process can take it in between.
/// </summary>
internal sealed class ReservedPorts : IDisposable
{
    private readonly Dictionary<int, Socket> _sockets = [];

    public int Next()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        // A port that is only bound can still be taken by a socket that names it and reuses addresses, as .NET's do.
        socket.Listen();
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _sockets.Add(port, socket);
        return port;
    }

    /// <summary>Lets the server listen on the reserved sockets. It fails for a port that was not reserved.</summary>
    public void UseIn(IWebHostBuilder server) => server.UseSockets(options =>
        options.CreateBoundListenSocket = endpoint => _sockets[((IPEndPoint)endpoint).Port]);

    public void Dispose()
    {
        foreach (var socket in _sockets.Values)
            socket.Dispose();
    }
}
