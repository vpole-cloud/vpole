// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     The security settings that the Kubernetes <c>restricted</c> Pod Security Standard requires. Runtime cell
///     namespaces enforce that standard, so every pod rendered into them must use these settings.
/// </summary>
public static class RestrictedPodSecurity
{
    public const string NamespaceLabelPrefix = "pod-security.kubernetes.io/";
    public const string EnforceLabel = NamespaceLabelPrefix + "enforce";
    public const string EnforceLevel = "restricted";
    public const string EnforceVersionLabel = NamespaceLabelPrefix + "enforce-version";

    /// <summary>Without <paramref name="userId" />, the image must declare a numeric non-root user.</summary>
    public static V1PodSecurityContext Pod(long? userId = null, long? groupId = null) => new()
    {
        RunAsNonRoot = true,
        RunAsUser = userId,
        RunAsGroup = groupId,
        FsGroup = groupId,
        FsGroupChangePolicy = groupId is null ? null : "OnRootMismatch",
        SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
    };

    /// <summary>
    ///     Images chosen by Pole should use a read-only root filesystem. Tenant images often write to theirs.
    /// </summary>
    public static V1SecurityContext Container(bool readOnlyRootFilesystem) => new()
    {
        AllowPrivilegeEscalation = false,
        RunAsNonRoot = true,
        ReadOnlyRootFilesystem = readOnlyRootFilesystem ? true : null,
        Capabilities = new V1Capabilities { Drop = ["ALL"] },
    };
}
