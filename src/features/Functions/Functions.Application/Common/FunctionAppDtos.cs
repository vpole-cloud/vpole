// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Functions.Application.Common;

/// <param name="Revision">
///     The version of the app: the number of its newest accepted revision, or 0 before the first one.
/// </param>
public sealed record FunctionAppDto(
    string Id,
    string TenantId,
    string ResourceGroupId,
    FunctionPlacementDto Placement,
    string Name,
    string FunctionRoute,
    string? ActiveRevisionId,
    string? PendingRevisionId,
    int NextRevisionNumber,
    int Revision,
    FunctionAppDesiredState DesiredState,
    FunctionAppStatus Status,
    FunctionQuotaAllocation AdmittedQuota,
    ImmutableHashSet<string> Tags,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    GitResourceStatus? GitOps,
    FunctionHandlerCountsDto? HandlerCounts
);

/// <param name="RevisionNumber">
///     The revision that the counts describe: the active one, or the newest one when none is active.
/// </param>
/// <param name="IsActive">Whether that revision is active. Otherwise none of its handlers runs yet.</param>
/// <param name="Http">How many handlers an HTTP call starts.</param>
/// <param name="Timer">How many handlers a schedule starts.</param>
public sealed record FunctionHandlerCountsDto(
    int RevisionNumber,
    bool IsActive,
    int Http,
    int Timer
)
{
    public static FunctionHandlerCountsDto Create(
        int revisionNumber,
        bool isActive,
        IReadOnlyCollection<FunctionHandlerSpec> handlers) => new(
        revisionNumber,
        isActive,
        handlers.Count(handler => handler.Trigger is HttpFunctionTriggerSpec),
        handlers.Count(handler => handler.Trigger is TimerFunctionTriggerSpec));
}

public sealed record FunctionPlacementDto(
    string ResourceDeploymentId,
    string RuntimeCellId
);

public sealed record FunctionRevisionDto(
    string Id,
    string FunctionAppId,
    int RevisionNumber,
    FunctionRevisionSpec Spec,
    FunctionRevisionStatus Status,
    DateTimeOffset CreatedAtUtc
);

/// <param name="FunctionApp">The app.</param>
/// <param name="ActiveRevision">The revision that serves, if one does.</param>
/// <param name="PendingRevision">The revision that starts, if one does.</param>
/// <param name="PublicUrl">
///     The address that the routes of the public handlers follow, or null when the installation sets none.
/// </param>
public sealed record FunctionAppDetailsDto(
    FunctionAppDto FunctionApp,
    FunctionRevisionDto? ActiveRevision,
    FunctionRevisionDto? PendingRevision,
    string? PublicUrl
);

public static class FunctionAppDtoExtensions
{
    public static FunctionAppDto ToDto(this FunctionApp app) => new(
        app.Id,
        app.TenantId,
        app.ResourceGroupId,
        new FunctionPlacementDto(app.Placement.ResourceDeploymentId, app.Placement.RuntimeCellId),
        app.Name,
        app.FunctionRoute,
        app.ActiveRevisionId,
        app.PendingRevisionId,
        app.NextRevisionNumber,
        app.Revision,
        app.DesiredState,
        app.Status,
        app.AdmittedQuota,
        app.Tags,
        app.CreatedAtUtc,
        app.UpdatedAtUtc,
        GitOps: null,
        HandlerCounts: null);

    public static FunctionRevisionDto ToDto(this FunctionRevision revision) => new(
        revision.Id,
        revision.FunctionAppId,
        revision.RevisionNumber,
        revision.Spec,
        revision.Status,
        revision.CreatedAtUtc);
}
