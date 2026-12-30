// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;

namespace Pole.Retention;

/// <summary>One setting for every kind of resource whose data vPole keeps after a deletion.</summary>
public sealed class DeletedResourceSettings
{
    public const string SectionName = "DeletedResources";

    /// <summary>
    ///     How long the data of a deleted resource can be restored. The end is stored at the deletion, so a new value does
    ///     not change the resources that are deleted already.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
}

public static class DeletedResourceRetentionRegistration
{
    /// <summary>Each feature that keeps deleted data calls it.</summary>
    public static IServiceCollection AddDeletedResourceRetention(this IServiceCollection services)
    {
        services.AddOptions<DeletedResourceSettings>()
            .BindConfiguration(DeletedResourceSettings.SectionName)
            .Validate(
                settings => settings.Retention > TimeSpan.Zero,
                $"{DeletedResourceSettings.SectionName}:{nameof(DeletedResourceSettings.Retention)} must be positive.")
            .ValidateOnStart();
        return services;
    }
}
