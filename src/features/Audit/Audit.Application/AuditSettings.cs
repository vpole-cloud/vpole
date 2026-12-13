// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;

namespace Pole.Features.Audit.Application;

public sealed class AuditSettings
{
    public const string SectionName = "Audit";
    public const int MinimumRetentionDays = 1;
    public const int MaximumRetentionDays = 3650;

    /// <summary>How long new records are kept. A changed value applies to records written afterwards.</summary>
    public int RetentionDays { get; set; } = 365;

    /// <summary>
    ///     Whether records of user and credential actors keep the client address, user agent and session of their
    ///     request. Off, records hold nothing beyond the change, its actor and its trace.
    /// </summary>
    public bool RecordRequestContext { get; set; } = true;
}

public sealed class AuditSettingsValidator : IValidateOptions<AuditSettings>
{
    public ValidateOptionsResult Validate(string? name, AuditSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return options.RetentionDays is < AuditSettings.MinimumRetentionDays or > AuditSettings.MaximumRetentionDays
            ? ValidateOptionsResult.Fail(
                $"{AuditSettings.SectionName}:{nameof(options.RetentionDays)} must be between " +
                $"{AuditSettings.MinimumRetentionDays} and {AuditSettings.MaximumRetentionDays}.")
            : ValidateOptionsResult.Success;
    }
}
