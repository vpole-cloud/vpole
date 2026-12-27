// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Auditing;

/// <summary>
///     Audit actions of the generic resource-deployment API. A record names the owning resource first,
///     so it appears on that resource's timeline, and the deployment second, named by its deployment target.
/// </summary>
internal static class ResourceDeploymentAudit
{
    public const string Namespace = "pole/resource-deployment";
    public const string Retried = Namespace + ".retried";

    /// <summary>The retried operation: apply or delete.</summary>
    public const string OperationField = "operation";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [new TenantAuditAction(Retried, AuditVisibility.ResourceReaders, [OperationField])]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    /// <summary>
    ///     A retry of <paramref name="deployment" />, which has the name of its owner. An owner that is no longer registered
    ///     is named by its ID.
    /// </summary>
    public static AppendTenantAuditRecordRequest RetryRecord(
        string tenantId,
        ResourceDeploymentDto deployment,
        RegisteredResource? owner,
        string operation,
        AuditActor actor) => new(
        tenantId,
        Retried,
        actor,
        [
            new AuditSubject(
                deployment.ResourceType,
                deployment.ResourceId,
                owner?.DisplayName ?? deployment.ResourceId,
                deployment.ResourceGroupId),
            new AuditSubject(
                Namespace,
                deployment.Id,
                owner?.DisplayName ?? deployment.ResourceId,
                deployment.ResourceGroupId),
        ],
        [AuditChange.WithValues(OperationField, null, operation)]);
}
