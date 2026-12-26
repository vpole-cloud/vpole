// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSOwnedStorageTests
{
    private const string DeploymentLabel = "vpole.cloud/resource-deployment-id";

    [Theory]
    [InlineData("Delete", true)]
    [InlineData(null, true)]
    [InlineData("Retain", false)]
    public async Task Only_a_delete_reclaim_policy_supports_automatic_cleanup(string? policy, bool supported)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.SetReclaimPolicy(policy);
        Assert.Equal(supported, await Storage(scenario).SupportsAutomaticReclaimAsync(default));
    }

    [Fact]
    public async Task An_existing_secret_is_never_replaced_and_must_match_its_owner_and_type()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var storage = Storage(scenario);
        await storage.EnsureSecretAsync(Secret(scenario, "first"), default);
        await storage.EnsureSecretAsync(Secret(scenario, "second"), default);
        Assert.Contains("first", scenario.ReadSecret(scenario.Options.BootstrapS3SecretName, "s3.json"));

        var changed = Secret(scenario, "first");
        changed.Type = "kubernetes.io/basic-auth";
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.EnsureSecretAsync(changed, default));

        using var foreign = new SeaweedFSKubernetesScenario();
        foreign.AddOwned("secrets", foreign.Options.BootstrapS3SecretName, DeploymentLabel);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Storage(foreign).EnsureSecretAsync(Secret(foreign, "first"), default));
    }

    [Fact]
    public async Task Cleanup_deletes_owned_claims_and_secrets_and_keeps_other_deployments()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.AddOwned("persistentvolumeclaims", "owned", configure: Protected);
        scenario.AddOwned("persistentvolumeclaims", "other", DeploymentLabel, Protected);
        scenario.AddOwned("secrets", scenario.Options.FilerConfigurationSecretName);
        var storage = Storage(scenario);

        Assert.False(await storage.CleanupAsync(default));
        Assert.Empty(scenario.Names("secrets"));
        Assert.False(await storage.CleanupAsync(default));
        // A claim that is already terminating is not deleted again.
        Assert.Single(scenario.Writes, request => request.Is("delete", "persistentvolumeclaims", "owned"));

        scenario.CompleteFinalizers("persistentvolumeclaims");
        Assert.True(await storage.CleanupAsync(default));
        Assert.Equal(["other"], scenario.Names("persistentvolumeclaims"));
    }

    [Fact]
    public async Task Cleanup_refuses_a_foreign_secret_with_an_owned_name()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var name = scenario.Options.MetadataCredentialsSecretName;
        scenario.AddOwned("secrets", name, DeploymentLabel);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Storage(scenario).CleanupAsync(default));
        Assert.True(scenario.Has("secrets", name));
    }

    [Theory]
    [InlineData("{0}-master-{0}-master-0", Namespace, true)]
    [InlineData("{0}-filer-{0}-filer-2", Namespace, true)]
    [InlineData("mount0-{0}-volume-1", Namespace, true)]
    [InlineData("{0}-metadata-3", Namespace, true)]
    [InlineData("{0}-metadata-3", "another-cell", false)]
    [InlineData("{0}-metadata-backup", Namespace, false)]
    [InlineData("mount0-another-volume-1", Namespace, false)]
    public async Task Cleanup_waits_for_exactly_the_volumes_bound_to_this_instance(
        string claim,
        string claimNamespace,
        bool waits)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var name = string.Format(System.Globalization.CultureInfo.InvariantCulture, claim, scenario.Name);
        scenario.AddOwned(
            "persistentvolumes",
            "pv",
            configure: volume => volume["spec"] = new System.Text.Json.Nodes.JsonObject
            {
                ["claimRef"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = name, ["namespace"] = claimNamespace
                }
            });
        // A volume that was never bound has no claim reference.
        scenario.AddOwned(
            "persistentvolumes",
            "unbound",
            configure: volume => volume["spec"] = new System.Text.Json.Nodes.JsonObject());

        Assert.Equal(!waits, await Storage(scenario).CleanupAsync(default));
        Assert.Empty(scenario.Writes);
    }

    private static SeaweedFSOwnedStorage Storage(SeaweedFSKubernetesScenario scenario) =>
        new(scenario.Client, scenario.Options);

    /// <summary>The claim protection controller keeps a claim until its pod no longer uses it.</summary>
    private static void Protected(System.Text.Json.Nodes.JsonObject claim) =>
        claim["metadata"]!["finalizers"] = new System.Text.Json.Nodes.JsonArray("kubernetes.io/pvc-protection");

    private static V1Secret Secret(SeaweedFSKubernetesScenario scenario, string key) =>
        SeaweedFSClusterManifests.BootstrapSecret(scenario.Options, new SeaweedFSCredentials(key, "secret"));
}
