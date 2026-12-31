// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace Pole.Testing.Tests;

[Trait(TestTraits.Layer, TestTraits.Layers.Fast)]
[Trait(TestTraits.Concern, "CI")]
[Trait(TestTraits.Feature, "KubernetesLab")]
public sealed class KubernetesLabCiContractTests
{
    [Fact]
    public void Github_workflow_protects_the_lab_from_runner_resource_pressure()
    {
        var workflow = ReadRepositoryFile(".github", "workflows", "kubernetes-lab.yml");

        // The selection job derives one backend matrix per profile; each job runs its own lane of it.
        Assert.Contains(
            "matrix: ${{ fromJSON(needs.selection.outputs.backend_matrix) }}",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("GATE_PROFILE: ${{ matrix.profile }}", workflow, StringComparison.Ordinal);
        Assert.Contains("--profile \"$GATE_PROFILE\" --lane \"$GATE_LANE\"", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "timeout-minutes: ${{ (matrix.lab || matrix.lane == 'integration') && 90 || 60 }}",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("Reclaim runner disk space", workflow, StringComparison.Ordinal);
        Assert.Contains("/usr/local/lib/android", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "python3 scripts/quality_gate.py backend --results-directory .artifacts/coverage/backend/raw",
            workflow,
            StringComparison.Ordinal);
        Assert.DoesNotContain("run: dotnet test\n", workflow, StringComparison.Ordinal);
        Assert.Contains("set +e", workflow, StringComparison.Ordinal);
        Assert.Contains("if [[ ! -f \"${state}\" ]]", workflow, StringComparison.Ordinal);
        Assert.Contains("describe nodes", workflow, StringComparison.Ordinal);
        Assert.Contains("get pods --all-namespaces --output wide", workflow, StringComparison.Ordinal);
        Assert.Contains("get events --all-namespaces", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Github_workflow_runs_the_full_profile_nightly_without_push_cancellation()
    {
        var workflow = ReadRepositoryFile(".github", "workflows", "kubernetes-lab.yml");
        const string fullRun = "${{ github.event_name == 'workflow_dispatch' || github.event_name == 'schedule' }}";

        Assert.Contains("  schedule:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("    - cron: \"", workflow, StringComparison.Ordinal);
        Assert.Contains($"full: {fullRun}", workflow, StringComparison.Ordinal);
        Assert.Contains($"FORCE_FULL: {fullRun}", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "${{ github.event_name == 'schedule' && 'nightly' || github.ref }}",
            workflow,
            StringComparison.Ordinal);
        // Every full-only step must use the shared output or the matrix, or nightly runs would skip it.
        Assert.DoesNotContain("if: github.event_name", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("&& github.event_name", workflow, StringComparison.Ordinal);
        // One lane runs the source, script and shell checks, so a wrong name here would skip them all.
        Assert.Contains("CHECKS_LANE: ${{ matrix.lane == 'fast' }}\n", workflow, StringComparison.Ordinal);
        Assert.Contains("shell-tests --profile \"$GATE_PROFILE\"", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Github_workflow_checks_every_job_of_a_full_run()
    {
        var workflow = ReadRepositoryFile(".github", "workflows", "kubernetes-lab.yml");

        foreach (var step in new[]
                 {
                     "- name: Start and verify the full lab\n        if: matrix.lab\n",
                     "- name: Reject leaked test resources\n        if: always() && matrix.lab\n",
                     "- name: Reject leaked test containers without a lab\n        if: always() && matrix.profile == 'full' && !matrix.lab\n",
                     "- name: Lab diagnostics\n        if: failure() && matrix.lab\n",
                     "- name: Export safe test evidence\n        if: always()\n",
                     "- name: Upload safe test evidence\n        if: always()\n",
                 })
            Assert.Contains(step, workflow, StringComparison.Ordinal);
        Assert.Contains("name: backend-test-evidence-${{ matrix.name }}", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Lab_tool_version_checks_consume_complete_command_output()
    {
        var script = ReadRepositoryFile("infrastructure", "kubernetes-lab", "lab.sh");

        Assert.Contains("awk '/k3d version/ { version = $3 } END { print version }'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("awk '/k3d version/ { print $3; exit }'", script, StringComparison.Ordinal);
        Assert.Contains("buildctl_version=\"$(\"${BUILDCTL_BIN}\" --version)\"", script, StringComparison.Ordinal);
        Assert.Contains("[[ \"${buildctl_version}\" == *\"${BUILDCTL_VERSION}\"* ]]", script, StringComparison.Ordinal);
        Assert.DoesNotContain("grep --fixed-strings --quiet \"${BUILDCTL_VERSION}\"", script, StringComparison.Ordinal);
    }

    private static string ReadRepositoryFile(params string[] segments) =>
        File.ReadAllText(Path.Combine([RepositoryPaths.FindRoot(), .. segments]));
}
