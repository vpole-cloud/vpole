// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Pole.Testing.Kubernetes;

/// <summary>
///     Loopback ports for Orleans silos, which cannot choose a free port themselves. Each is held from its choice on, and
///     its silo gets the same socket, so no other process can take it in between.
/// </summary>
public sealed class ReservedSiloPorts : IDisposable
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

    /// <summary>
    ///     Lets the silo listen on the reserved sockets. Call it after Orleans was added. The silo fails to start on a port
    ///     that was not reserved, except 0, for which the system chooses a free one at that moment.
    /// </summary>
    public void UseIn(IServiceCollection services)
    {
        // Orleans registers one factory for silos and one for clients, under keys that are not public.
        var listeners = services.Where(service =>
                service.IsKeyedService && service.ServiceType == typeof(IConnectionListenerFactory))
            .ToArray();
        if (listeners.Length == 0)
            throw new InvalidOperationException("Orleans has no connection listener to replace.");
        foreach (var listener in listeners)
        {
            services.Remove(listener);
            services.AddKeyedSingleton<IConnectionListenerFactory>(
                listener.ServiceKey,
                (provider, _) => new SocketTransportFactory(
                    Options.Create(
                        new SocketTransportOptions
                        {
                            CreateBoundListenSocket = Bind,
                        }),
                    provider.GetRequiredService<ILoggerFactory>()));
        }
    }

    private Socket Bind(EndPoint endpoint) => endpoint is IPEndPoint { Port: 0 }
        ? SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint)
        : _sockets[((IPEndPoint)endpoint).Port];

    public void Dispose()
    {
        foreach (var socket in _sockets.Values)
            socket.Dispose();
    }
}
