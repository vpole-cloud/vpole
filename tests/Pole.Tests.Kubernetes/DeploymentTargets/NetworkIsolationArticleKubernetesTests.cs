// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Kubernetes.DeploymentTargets;

/// <summary>
///     Follows the Guide article "Check network isolation" with the files and commands that the article shows, so it
///     cannot promise a result that a real cluster does not give. Only the name of the namespace differs.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "DeploymentTargets")]
public sealed partial class NetworkIsolationArticleKubernetesTests(
    KubernetesClusterFixture clusterFixture
) : KubernetesIntegrationTestBase(clusterFixture)
{
    private const string ArticleNamespace = "vpole-check";
    private static readonly TimeSpan RulesTimeout = TimeSpan.FromMinutes(2);
    private static readonly bool[] WithoutRules = [true, true, true];
    private static readonly bool[] WithRules = [false, true, false];
    private readonly string _directory = Directory.CreateTempSubdirectory("pole-isolation-").FullName;

    public override async Task DisposeAsync()
    {
        Directory.Delete(_directory, recursive: true);
        await base.DisposeAsync();
    }

    [KubernetesFact]
    public async Task The_commands_of_the_article_show_what_its_table_says()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        var article = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "network-isolation.md"), ct);
        Assert.Equal(
            ["8080 open closed", "8081 open open", "API open closed"],
            TableRow().Matches(article).Select(row => $"{row.Groups[1]} {row.Groups[2]} {row.Groups[3]}"));
        var blocks = CodeBlock()
            .Matches(article)
            .Select(block => (Language: block.Groups[1].Value,
                Text: block.Groups[2].Value.Replace(ArticleNamespace, NamespaceName, StringComparison.Ordinal)))
            .ToList();
        Assert.Equal(["yaml", "sh", "sh", "sh", "yaml", "sh", "sh"], blocks.Select(block => block.Language));
        await File.WriteAllTextAsync(Path.Combine(_directory, "pods.yaml"), blocks[0].Text, ct);
        await File.WriteAllTextAsync(Path.Combine(_directory, "rules.yaml"), blocks[4].Text, ct);
        // The variable lives as long as the window of the reader. Here every command has a shell of its own.
        var connections = Commands(blocks[3].Text).Select(command => blocks[2].Text + command).ToList();
        Assert.Equal(WithRules.Length, connections.Count);

        foreach (var command in Commands(blocks[1].Text))
            await RunAsync(command, ct);
        Assert.Equal(WithoutRules, await TryAsync(connections, ct));

        await RunAsync(blocks[5].Text, ct);
        var waited = Stopwatch.StartNew();
        var result = await TryAsync(connections, ct);
        while (!result.SequenceEqual(WithRules) && waited.Elapsed < RulesTimeout)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            result = await TryAsync(connections, ct);
        }

        Assert.Equal(WithRules, result);
        // The result is no moment between two states: it stays.
        Assert.Equal(WithRules, await TryAsync(connections, ct));
        // The last command deletes the namespace. The base class does it, because it checks the owner first.
        Assert.Equal($"kubectl delete namespace {NamespaceName}", blocks[6].Text.Trim());
    }

    /// <summary>Whether each connection is open. Every other answer than the two of the article is a failure.</summary>
    private async Task<bool[]> TryAsync(IReadOnlyList<string> commands, CancellationToken ct)
    {
        var open = new bool[commands.Count];
        for (var index = 0; index < commands.Count; index++)
        {
            var (exitCode, output) = await ShellAsync(commands[index], ct);
            open[index] = exitCode == 0;
            Assert.Contains(
                open[index] ? "open" : "command terminated with exit code 1",
                output,
                StringComparison.Ordinal);
        }

        return open;
    }

    /// <summary>The commands of a block. One that ends with a backslash goes on in the next line.</summary>
    private static string[] Commands(string block) =>
        CommandEnd().Split(block).Where(command => command.Length > 0).ToArray();

    private async Task RunAsync(string command, CancellationToken ct)
    {
        var (exitCode, output) = await ShellAsync(command, ct);
        Assert.True(exitCode == 0, output);
    }

    /// <summary>Runs a command as a reader would, with the kubectl and the cluster of the lab.</summary>
    private async Task<(int ExitCode, string Output)> ShellAsync(string command, CancellationToken ct)
    {
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = _directory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-c");
        // "command" keeps the function from calling itself when the binary has the same name.
        start.ArgumentList.Add(
            "kubectl() { command \"$POLE_KUBECTL\" --kubeconfig \"$POLE_KUBECONFIG\" --context \"$POLE_CONTEXT\" \"$@\"; }\n" +
            command);
        start.Environment["POLE_KUBECTL"] = Target.KubectlPath;
        start.Environment["POLE_KUBECONFIG"] = Target.KubeconfigPath;
        start.Environment["POLE_CONTEXT"] = Target.Context;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The shell did not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output + await error);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                // It ended meanwhile.
            }

            throw;
        }
    }

    [GeneratedRegex(@"^```(\w+)\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"(?<!\\)\n")]
    private static partial Regex CommandEnd();

    [GeneratedRegex(@"^\| (?:Server, port |Kubernetes )(\w+) *\| (\w+) *\| (\w+) *\|$", RegexOptions.Multiline)]
    private static partial Regex TableRow();
}
