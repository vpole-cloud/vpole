// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Contracts;

/// <summary>Automation sources shared by several features, so their records name the same actor type.</summary>
public static class AuditSourceTypes
{
    /// <summary>A GitOps repository source; the run is the GitOps run that applied the change.</summary>
    public const string GitOps = "pole/gitops-source";

    public static AuditActor GitOpsRun(string sourceId, string runId) =>
        new AuditAutomationActor(GitOps, sourceId, runId, null);
}
