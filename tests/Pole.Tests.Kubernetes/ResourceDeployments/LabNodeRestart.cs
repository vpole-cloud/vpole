// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Kubernetes.ResourceDeployments;

/// <summary>
///     Restarts a node of the lab as a loss of power does. A node is a container of k3d: all its processes end at once, and
///     it gets a new network namespace, so no rule of the network policy controller is left. Its disk stays. The kernel
///     itself does not start again.
/// </summary>
/// <remarks>
///     It works only in a CI job that asked for it and created the lab itself. A normal stop is no restart here: k3d drains
///     a server before it stops, which moves the pods away.
/// </remarks>
internal sealed class LabNodeRestart
{
    private const string AllowedRun = "POLE_LAB_NODE_RESTART_RUN";
    private readonly KubernetesLabState _lab;
    private readonly KubernetesLabTarget _target;

    private LabNodeRestart(KubernetesLabState lab, KubernetesLabTarget target)
    {
        _lab = lab;
        _target = target;
    }

    /// <summary>Fails before anything has changed unless this job created the lab.</summary>
    public static LabNodeRestart Require(KubernetesClusterFixture fixture)
    {
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" || string.IsNullOrEmpty(run) ||
            Environment.GetEnvironmentVariable(AllowedRun) != run || string.IsNullOrEmpty(workspace) ||
            !fixture.State.StatePath.StartsWith(
                Path.GetFullPath(workspace) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) || fixture.State.Runtime.Name != "docker")
            throw new InvalidOperationException("Nodes are restarted only in the lab that the same CI job created.");
        return new LabNodeRestart(fixture.State, fixture.Target);
    }

    /// <returns>When the node started again. The node is ready and the API server answers.</returns>
    public async Task<DateTime> RestartAsync(
        IKubernetes kubernetes,
        V1Node node,
        CancellationToken ct)
    {
        var name = node.Metadata.Name;
        var before = await InspectAsync(name, ct);
        await DockerAsync(["kill", "--signal", "KILL", before.Id], ct);
        while ((await InspectAsync(name, ct)).Running)
            await Task.Delay(100, ct);
        await DockerAsync(["start", before.Id], ct);
        var after = await InspectAsync(name, ct);
        Assert.True(after.Running);
        Assert.True(after.Started > before.Started);
        // K3s does not start on another address than the one in its Node object.
        Assert.Equal(before.Addresses, after.Addresses);

        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
                request.CancelAfter(TimeSpan.FromSeconds(10));
                var current = await kubernetes.CoreV1.ReadNodeAsync(name, cancellationToken: request.Token);
                if (current.Status.Conditions.Any(condition => condition is { Type: "Ready", Status: "True" } &&
                        condition.LastHeartbeatTime > after.Started))
                    return after.Started;
            }
            catch (Exception exception) when (IsUnavailable(exception, ct))
            {
                // The node of the API server restarts too.
            }

            await Task.Delay(500, ct);
        }

        throw new TimeoutException("The restarted node did not become ready.");
    }

    /// <summary>The API server does not answer, or not yet correctly, while its node starts.</summary>
    public static bool IsUnavailable(Exception exception, CancellationToken ct) => exception switch
    {
        HttpRequestException or IOException => true,
        OperationCanceledException => !ct.IsCancellationRequested,
        HttpOperationException http => (int)http.Response.StatusCode >= 500,
        _ => false,
    };

    /// <summary>Reads the container of a node and proves that it belongs to this lab.</summary>
    private async Task<NodeContainer> InspectAsync(string name, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await DockerAsync(["inspect", "--type", "container", name], ct));
        var container = document.RootElement.EnumerateArray().Single();
        var labels = container.GetProperty("Config").GetProperty("Labels");
        Assert.Equal($"/{name}", container.GetProperty("Name").GetString());
        Assert.Equal("kubernetes-lab", labels.GetProperty("vpole.cloud/owned-by").GetString());
        Assert.Equal(_lab.InstanceId, labels.GetProperty("test.vpole.cloud/lab-instance-id").GetString());
        Assert.Equal(_target.ClusterName, labels.GetProperty("k3d.cluster").GetString());
        Assert.Contains(labels.GetProperty("k3d.role").GetString(), new[] { "agent", "server" });
        var state = container.GetProperty("State");
        return new NodeContainer(
            container.GetProperty("Id").GetString()!,
            state.GetProperty("Running").GetBoolean(),
            DateTimeOffset.Parse(state.GetProperty("StartedAt").GetString()!, CultureInfo.InvariantCulture).UtcDateTime,
            string.Join(
                ' ',
                container.GetProperty("NetworkSettings")
                    .GetProperty("Networks")
                    .EnumerateObject()
                    .Select(network => $"{network.Name}={network.Value.GetProperty("IPAddress").GetString()}")
                    .Order(StringComparer.Ordinal)));
    }

    private async Task<string> DockerAsync(string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (_lab.Runtime.DockerHost is { } host)
            start.Environment["DOCKER_HOST"] = host;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await error;
        return process.ExitCode == 0
            ? await output
            : throw new InvalidOperationException($"docker {arguments[0]} failed with exit code {process.ExitCode}.");
    }

    private sealed record NodeContainer(
        string Id,
        bool Running,
        DateTime Started,
        string Addresses
    );
}
