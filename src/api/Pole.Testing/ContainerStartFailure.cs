// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Docker.DotNet;

namespace Pole.Testing;

/// <summary>
///     Describes a failed container start with fixed words only. scripts/export_test_evidence.py publishes the same words
///     and nothing else, so that no text of the runtime leaves CI.
/// </summary>
public static partial class ContainerStartFailure
{
    public const string Unlisted = "unlisted";

    /// <summary>The cleanup helper is the container that Testcontainers starts before the first one of a process.</summary>
    private const string Helper = "DotNet.Testcontainers.Containers.ResourceReaper.";

    /// <summary>
    ///     A method that is in the stack only when that step failed, the step, and the step when the cleanup helper failed.
    ///     The order matters: the methods of a later entry can also be in the stack of an earlier one.
    /// </summary>
    private static readonly (string Method, string Step, string HelperStep)[] Methods =
    [
        ("DotNet.Testcontainers.Clients.DockerSystemOperations.GetIsWindowsEngineEnabled(", "runtime-version",
            "runtime-version"),
        ("DotNet.Testcontainers.Clients.DockerImageOperations.CreateAsync(", "image-pull", "helper-image"),
        ("DotNet.Testcontainers.Clients.DockerImageOperations.ByIdAsync(", "image-lookup", "helper-image"),
        ("DotNet.Testcontainers.Containers.DockerContainer.UnsafeCreateAsync(", "create", "helper-create"),
        ("DotNet.Testcontainers.Clients.TestcontainersClient.StartAsync(", "start", "helper-start"),
        ("DotNet.Testcontainers.Containers.DockerContainer.UnsafeStartAsync(", "answer", "helper-answer"),
        (Helper + "GetAndStartNewAsync(", Unlisted, "helper-answer"),
    ];

    /// <summary>A server error of the runtime can pass by itself. Any other answer needs a change, such as a wrong image name.</summary>
    public static bool IsServerError(Exception exception) =>
        exception is DockerApiException { StatusCode: var status } && (int)status is >= 500 and <= 599;

    public static int? Status(Exception exception) =>
        exception is DockerApiException { StatusCode: var status } ? (int)status : null;

    public static string Step(Exception exception)
    {
        var frames = (exception.StackTrace ?? "").Split('\n');
        // The innermost call is first. The frames after the last one of the helper belong to the container that needed it.
        var helper = Array.FindLastIndex(frames, frame => frame.Contains(Helper, StringComparison.Ordinal));
        var relevant = helper < 0 ? frames : frames[..(helper + 1)];
        foreach (var (method, step, helperStep) in Methods)
            if (relevant.Any(frame => frame.Contains(method, StringComparison.Ordinal)))
                return helper < 0 ? step : helperStep;
        return Unlisted;
    }

    public static string Cause(Exception exception)
    {
        if (exception is not DockerApiException { Message: var message })
            return Unlisted;
        if (PullLimit().IsMatch(message))
            return "pull-limit";
        if (PortInUse().IsMatch(message))
            return "port-in-use";
        if (ImagePull().IsMatch(message))
            return "image-pull";
        return ImageRegistry().IsMatch(message) ? "image-registry" : Unlisted;
    }

    /// <summary>The texts of a registry that refuses a download because of its limit. Also PULL_LIMIT in the export script.</summary>
    [GeneratedRegex(
        "toomanyrequests|429 Too Many Requests|pull rate limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex PullLimit();

    [GeneratedRegex("address already in use|port is already allocated", RegexOptions.CultureInvariant)]
    private static partial Regex PortInUse();

    /// <summary>Also IMAGE_PULL in the export script.</summary>
    [GeneratedRegex(
        "TLS handshake timeout|i/o timeout|connection reset|unexpected EOF",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImagePull();

    /// <summary>The registries of the browser image and of the cleanup helper. Also IMAGE_REGISTRY in the export script.</summary>
    [GeneratedRegex(@"mcr\.microsoft\.com|docker\.io", RegexOptions.CultureInvariant)]
    private static partial Regex ImageRegistry();
}
