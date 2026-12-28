// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Pole.Features.Core.Kubernetes;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>Runs the script with its pinned image.</summary>
public sealed class NetworkPolicyWaitImageTests
{
    [Fact]
    public async Task Container_ends_only_when_dns_answers_and_the_api_server_is_closed()
    {
        const string closed = "Closed: check 1 of 3.\nClosed: check 2 of 3.\nClosed: check 3 of 3.";
        var waiting = NetworkPolicyWait.Container("wait", NetworkPolicyWait.DefaultImage);
        ContainerRuntimeBootstrap.ConfigureFromLabStateIfAvailable();
        await using var container = new ContainerBuilder(waiting.Image).WithTestOwnership(TestRunIdentity.Create())
            .WithEnvironment("KUBERNETES_SERVICE_HOST", "127.0.0.1")
            .WithEnvironment("KUBERNETES_SERVICE_PORT", "6443")
            .WithResourceMapping(Encoding.ASCII.GetBytes(waiting.Command[2]), FilePath.Of("/wait.sh"))
            .WithResourceMapping(Encoding.ASCII.GetBytes("cluster.example 192.0.2.1\n"), FilePath.Of("/dns.conf"))
            .WithCommand("sleep", "120")
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await container.StartAsync(ct);
        await ShellAsync("printf 'search a.svc.cluster.example\\nnameserver 127.0.0.1\\n' > /etc/resolv.conf");

        // Without a working nc every address looks closed.
        await ShellAsync("mkdir /broken && printf '#!/bin/sh\\nexit 1\\n' > /broken/nc && chmod +x /broken/nc");
        Assert.Equal(
            (1, "Failed: nc of this image cannot open a connection."),
            await WaitAsync(30, "PATH=/broken:$PATH "));

        // Without DNS a closed port proves nothing. The signal of timeout ends the script through its own handler.
        Assert.Equal((1, "Waiting: the DNS server does not answer."), await WaitAsync(6));

        // It never closes.
        await ShellAsync("dnsd -c /dns.conf >/dev/null 2>&1 & nc -lk -p 6443 -e true >/dev/null 2>&1 & sleep 1");
        Assert.Equal((1, "Waiting: the API server is still reachable."), await WaitAsync(6));

        // It closes while the pod waits.
        await ShellAsync("(sleep 3; killall nc) >/dev/null 2>&1 &");
        Assert.Equal((0, $"Waiting: the API server is still reachable.\n{closed}"), await WaitAsync(30));

        // Closed from the beginning, and an address that drops everything.
        Assert.Equal((0, closed), await WaitAsync(30));
        Assert.Equal((0, closed), await WaitAsync(30, "KUBERNETES_SERVICE_HOST=192.0.2.1 "));

        async Task<string> ShellAsync(string command)
        {
            var result = await container.ExecAsync(["sh", "-c", command], ct);
            Assert.True(result.ExitCode == 0, result.Stderr);
            return result.Stdout;
        }

        async Task<(long? ExitCode, string Lines)> WaitAsync(int seconds, string environment = "")
        {
            var result = await container.ExecAsync(["sh", "-c", $"{environment}timeout {seconds} sh /wait.sh"], ct);
            return (result.ExitCode,
                string.Join('\n', result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct()));
        }
    }
}
