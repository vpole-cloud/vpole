// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.Common;

public sealed record RuntimeCellDto(
    string Id,
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    long DesiredGeneration,
    long ObservedGeneration,
    string State,
    string? FailureCode,
    DateTime? RetryNotBeforeUtc,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

internal static class RuntimeCellDtoExtensions
{
    public static RuntimeCellDto ToDto(this RuntimeCell cell)
    {
        var (failureCode, retryNotBeforeUtc) = cell.State switch
        {
            FailedRuntimeCellState failed => (failed.FailureCode, failed.RetryNotBeforeUtc),
            VerifyingRuntimeCellState verifying => (verifying.FailureCode, verifying.NextCheckAtUtc),
            _ => ((string?)null, (DateTime?)null),
        };
        return new RuntimeCellDto(
            cell.Id,
            cell.ResourceGroupId,
            cell.IsolationScopeId,
            cell.DeploymentTargetId,
            cell.KubernetesNamespace,
            cell.DesiredGeneration,
            cell.ObservedGeneration,
            cell.State switch
            {
                ProvisioningRuntimeCellState => "provisioning",
                ReadyRuntimeCellState or VerifyingRuntimeCellState => "ready",
                FailedRuntimeCellState => "failed",
                DeletingRuntimeCellState => "deleting",
                DeletedRuntimeCellState => "deleted",
                _ => throw new InvalidOperationException(
                    $"Unsupported runtime cell state '{cell.State.GetType().Name}'."),
            },
            failureCode,
            retryNotBeforeUtc,
            cell.CreatedAtUtc,
            cell.UpdatedAtUtc);
    }
}
