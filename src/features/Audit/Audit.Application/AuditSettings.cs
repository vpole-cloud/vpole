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

    /// <summary>IP databases that describe public client addresses. vPole ships and downloads none.</summary>
    public AuditNetworkSettings Network { get; set; } = new();
}

public sealed class AuditNetworkSettings
{
    public const int MaximumDatabases = 8;

    /// <summary>Databases in priority order: the first one that knows an attribute supplies it.</summary>
    public List<AuditNetworkDatabaseSettings> Databases { get; set; } = [];
}

/// <summary>An MMDB file supplied by the operator, read again when the file changes.</summary>
public sealed class AuditNetworkDatabaseSettings
{
    public const int MaximumProviderLength = 64;
    public const int MaximumAttributionLength = 200;

    public string Path { get; set; } = string.Empty;

    /// <summary>The file's schema: <c>geoip2</c> (MaxMind GeoIP2/GeoLite2, DB-IP) or <c>ipinfo</c> (IPinfo).</summary>
    public AuditNetworkDatabaseFormat? Format { get; set; }

    /// <summary>The provider's name, shown with the attributes it supplied.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>The credit the provider's licence asks for, such as "IP Geolocation by DB-IP".</summary>
    public string? Attribution { get; set; }

    /// <summary>The link the provider's licence asks for, shown with <see cref="Attribution" />.</summary>
    public string? AttributionUrl { get; set; }
}

public enum AuditNetworkDatabaseFormat
{
    GeoIp2,
    IpInfo,
}

public sealed class AuditSettingsValidator : IValidateOptions<AuditSettings>
{
    public ValidateOptionsResult Validate(string? name, AuditSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        if (options.RetentionDays is < AuditSettings.MinimumRetentionDays or > AuditSettings.MaximumRetentionDays)
            failures.Add(
                $"{AuditSettings.SectionName}:{nameof(options.RetentionDays)} must be between " +
                $"{AuditSettings.MinimumRetentionDays} and {AuditSettings.MaximumRetentionDays}.");

        var databases = options.Network.Databases;
        if (databases.Count > AuditNetworkSettings.MaximumDatabases)
            failures.Add(
                $"{AuditSettings.SectionName}:Network:Databases may list at most " +
                $"{AuditNetworkSettings.MaximumDatabases} databases.");
        for (var index = 0; index < databases.Count; index++)
            failures.AddRange(
                Failures(databases[index])
                    .Select(failure => $"{AuditSettings.SectionName}:Network:Databases:{index}:{failure}"));

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static IEnumerable<string> Failures(AuditNetworkDatabaseSettings database)
    {
        if (string.IsNullOrWhiteSpace(database.Path))
            yield return "Path is required.";
        else if (!File.Exists(database.Path))
            yield return $"Path '{database.Path}' does not name a readable file.";
        if (database.Format is null)
            yield return "Format must be geoip2 or ipinfo.";
        if (string.IsNullOrWhiteSpace(database.Provider) ||
            database.Provider.Length > AuditNetworkDatabaseSettings.MaximumProviderLength)
            yield return
                $"Provider is required and at most {AuditNetworkDatabaseSettings.MaximumProviderLength} characters.";
        if (database.Attribution?.Length > AuditNetworkDatabaseSettings.MaximumAttributionLength)
            yield return
                $"Attribution must be at most {AuditNetworkDatabaseSettings.MaximumAttributionLength} characters.";
        if (database.AttributionUrl is not null &&
            !(Uri.TryCreate(database.AttributionUrl, UriKind.Absolute, out var url) &&
                (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)))
            yield return "AttributionUrl must be an absolute http or https URL.";
    }
}
