// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Endpoints.Operations;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Contracts;

namespace Pole.Features.Backups.Application.Common;

public static class BackupOperationHttpMappings
{
    /// <summary>The same code and title the Mediator returns for an operation outside the caller's read scope.</summary>
    public static HttpProblem MapOperationMissing(BackupOperationMissing _) => Problem(
        404,
        BackupOperationGroupLocator.NotFound.Code,
        BackupOperationGroupLocator.NotFound.Title);

    public static HttpProblem MapCommandIdempotencyConflict(BackupCommandIdempotencyConflict _) => Problem(
        409,
        "backups.idempotency-conflict",
        "Idempotency key belongs to a different backup command");

    public static HttpProblem MapPolicyChangedDuringBackupRequest(BackupPolicyChangedDuringBackupRequest _) => Problem(
        409,
        "backups.policy-changed",
        "Backup policy changed during the request");

    public static HttpProblem MapRestoreNameInvalid(BackupRestoreNameInvalid error) => Problem(
        422,
        "backups.invalid-restore-name",
        error.Rule);

    public static HttpProblem MapRestoreStorageTooSmall(BackupRestoreStorageTooSmall _) => Problem(
        422,
        "backups.insufficient-restore-storage",
        "Restore storage is smaller than the source data volume");

    public static HttpProblem MapRestoreProfileChoiceRequired(BackupRestoreProfileChoiceRequired error) => Problem(
        422,
        "backups.restore-profile-required",
        "An original profile of this archive is unavailable; choose another",
        ("computeProfile", error.Compute),
        ("storageProfile", error.Storage));

    public static HttpProblem MapRestoreRuntimeClassUnsupported(BackupRestoreComputeRuntimeClassUnsupported error) =>
        Problem(
            422,
            "backups.restore-runtime-class-unsupported",
            "This service cannot use a compute profile with a runtime class",
            ("computeProfileId", error.ComputeProfileId));

    public static HttpProblem MapRestoreCopyUnavailable(BackupRestoreCopyUnavailable _) => Problem(
        422,
        "backups.target-unavailable",
        "Selected backup copy is unavailable");

    public static HttpProblem MapRestoreTimeUnavailable(BackupRestoreTimeUnavailable _) => Problem(
        422,
        "backups.target-unavailable",
        "Recovery time has no suitable completed base backup");

    public static HttpProblem MapRestoreTimeUnsupported(BackupRestoreTimeUnsupported _) => Problem(
        422,
        "backups.unsupported-provider",
        "Time recovery is not supported for this service");

    public static HttpProblem MapRestoreSelectionInvalid(BackupRestoreSelectionInvalid _) => Problem(
        400,
        "backups.invalid-target-time",
        "Select one backup copy or an offset recovery time");

    private static HttpProblem Problem(
        int status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));
}
