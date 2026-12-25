// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Docker.DotNet;
using DotNet.Testcontainers.Containers;

namespace Pole.Testing;

/// <summary>
///     Starts a container that must know its host port before it exists, such as a Mongo replica set member. Nothing
///     can hold the port until the runtime binds it, so another process may take it first; only then a new port is tried.
///     Prefer a port assigned by the runtime when the container does not need to know it.
/// </summary>
public static class FixedPortContainer
{
    public const int MaximumAttempts = 3;

    public static async Task<(IContainer Container, int Port)> StartAsync(
        Func<int, IContainer> build,
        Func<int>? choosePort = null,
        string? evidenceDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        TestPhaseJournal? journal = null;
        for (var attempt = 1;; attempt++)
        {
            var port = (choosePort ?? FreePort)();
            var container = build(port);
            try
            {
                await container.StartAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                var removed = await TryRemoveAsync(container);
                if (!IsPortTaken(exception, port))
                {
                    journal?.Record(TestPhase.Failed, attempt: attempt);
                    throw;
                }

                Report($"attempt {attempt} of {MaximumAttempts}: the chosen host port was taken");
                journal ??= new TestPhaseJournal("fixed port container start", evidenceDirectory);
                journal.Record(TestPhase.ContainerPortTaken, attempt: attempt);
                if (!removed || attempt == MaximumAttempts)
                {
                    journal.Record(TestPhase.Failed, attempt: attempt);
                    throw;
                }

                continue;
            }

            if (journal is not null)
            {
                Report($"started on attempt {attempt}");
                journal.Record(TestPhase.ContainerStarted, attempt: attempt);
            }

            return (container, port);
        }
    }

    /// <summary>
    ///     Only these texts mean a taken port. An unknown text is a different failure and is not retried.
    ///     PORT_TAKEN in scripts/export_test_evidence.py recognizes the same texts.
    /// </summary>
    private static bool IsPortTaken(Exception exception, int port) =>
        exception is DockerApiException { ResponseBody: { } response } && new[]
        {
            // Rootless podman, whoever holds the port.
            $"rootlessport listen tcp :{port}: bind: address already in use",
            // Docker 28, when a process or an outgoing connection holds the port. It also names the container address.
            $@"failed to bind host port for (0\.0\.0\.0|\[::\]):{port}:[0-9.]+:[0-9]+/tcp: address already in use",
            // Docker 29, in the same case.
            $@"failed to bind host port (0\.0\.0\.0|\[::\]):{port}/tcp: address already in use",
            // Docker 28 and 29, when another container holds the port.
            $@"Bind for 0\.0\.0\.0:{port} failed: port is already allocated",
        }.Any(text => Regex.IsMatch(response, text, RegexOptions.CultureInvariant));

    /// <summary>The runtime keeps a container that failed to start. Disposal removes exactly that container.</summary>
    private static async Task<bool> TryRemoveAsync(IContainer container)
    {
        try
        {
            await container.DisposeAsync();
            return true;
        }
        catch (Exception exception)
        {
            // The caller reports why the start failed; this must not replace it.
            Report($"the failed container could not be removed ({exception.GetType().Name})");
            return false;
        }
    }

    /// <summary>The runtime publishes a port on every address, so it must be free on all of them.</summary>
    private static int FreePort()
    {
        using var listener = new TcpListener(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        if (Socket.OSSupportsIPv6)
            listener.Server.DualMode = true;
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Report(string message) => Console.WriteLine($"[Pole.Testing] Container start: {message}.");
}
