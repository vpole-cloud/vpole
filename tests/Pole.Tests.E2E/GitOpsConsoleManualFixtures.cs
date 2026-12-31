// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Testing;
using Xunit;

namespace Pole.Tests.E2E;

public sealed partial class GitOpsRepositoryFlowE2ETests
{
    private async Task<ConsoleManualIdentities> CreateConsoleManualInventoryAsync(
        string profile,
        string value,
        CancellationToken ct)
    {
        var group = await JsonAsync(
            HttpMethod.Post,
            "/api/v1/resource-groups",
            new
            {
                name = ConsoleAdoptedGroup,
                description = "Manual console adoption",
                tags = new[] { "e2e" },
            },
            ct);
        var groupId = group.GetProperty("id").GetString()!;
        var probe = new
        {
            http = new { path = "/", port = "8080" },
            initialDelaySeconds = 0,
            periodSeconds = 2,
            timeoutSeconds = 1,
            failureThreshold = 3,
            successThreshold = 1,
        };
        var web = await JsonAsync(
            HttpMethod.Post,
            "/api/v1/web-services",
            new
            {
                name = ConsoleAdoptedWeb,
                resourceGroup = ConsoleAdoptedGroup,
                exposure = "Private",
                tags = new[] { "e2e" },
                spec = new
                {
                    image = new { server = "docker.io", name = "nginxinc/nginx-unprivileged", tag = "1.27.5-alpine" },
                    config = new
                    {
                        environmentVariables = new Dictionary<string, string>(),
                        secretEnvironmentReferences = new { },
                        portMappings = new[]
                        {
                            new { name = "http", servicePort = 80, targetPort = "8080", protocol = "TCP" },
                        },
                    },
                    autoscaling = (object?)null,
                    probes = new { startup = probe, liveness = probe, readiness = probe },
                },
                placement = new
                {
                    computeProfile = profile,
                },
                replicas = 1,
            },
            ct);
        var webId = web.GetProperty("id").GetString()!;
        var secret = await JsonAsync(
            HttpMethod.Post,
            "/api/v1/secrets",
            new
            {
                resourceGroup = ConsoleAdoptedGroup,
                name = ConsoleAdoptedSecret,
                purpose = "Manual console adoption",
                values = new Dictionary<string, string> { ["password"] = value },
            },
            ct);
        var secretId = secret.GetProperty("id").GetString()!;
        await JsonAsync(
            HttpMethod.Post,
            $"/api/v1/secrets/{ConsoleAdoptedSecret}/bindings",
            new
            {
                // A manifest adopts a binding only under the name that the binding already has.
                name = ConsoleAdoptedBinding,
                consumer = new { kind = "WebService", name = ConsoleAdoptedWeb },
            },
            ct);
        var usage = await JsonAsync(HttpMethod.Get, $"/api/v1/secrets/{secretId}/usage", null, ct);
        var binding = Assert.Single(usage.EnumerateArray()).GetProperty("binding");
        return new ConsoleManualIdentities(
            groupId,
            webId,
            secretId,
            binding.GetProperty("id").GetString()!,
            SecretVersion: 1);
    }

    private static IReadOnlyList<RepositoryExampleFile> ConsoleAdoptionFiles(string profile)
    {
        var files = RepositoryExampleFiles.Read("src/features/GitOps/examples/minimal/manifests", "console")
            .Concat(
                RepositoryExampleFiles.Read("src/features/GitOps/examples/full/manifests", "console")
                    .Where(file => file.Path.EndsWith("/secret.yaml", StringComparison.Ordinal) || file.Path.EndsWith(
                        "/secret-binding-web.yaml",
                        StringComparison.Ordinal)));
        return files.Select(file => file with
            {
                Content = file.Content
                    .Replace("gitops-minimal-group", ConsoleAdoptedGroup, StringComparison.Ordinal)
                    .Replace("gitops-mixed-group", ConsoleAdoptedGroup, StringComparison.Ordinal)
                    .Replace("gitops-mixed-auth", ConsoleAdoptedSecret, StringComparison.Ordinal)
                    .Replace("mixed-web-binding", ConsoleAdoptedBinding, StringComparison.Ordinal)
                    .Replace("minimal-web", ConsoleAdoptedWeb, StringComparison.Ordinal)
                    .Replace("mixed-web", ConsoleAdoptedWeb, StringComparison.Ordinal)
                    .Replace("  isolationScope: gitops-mixed-scope\n", "", StringComparison.Ordinal)
                    .Replace("demo-compute", profile, StringComparison.Ordinal),
            })
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private sealed record ConsoleManualIdentities(
        string Group,
        string Web,
        string Secret,
        string Binding,
        long SecretVersion
    );
}
