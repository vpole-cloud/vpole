// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using MaxMind.Db;
using Microsoft.Extensions.Logging;
using Pole.Features.Audit.Application.Records;

namespace Pole.Features.Audit.Application.Network;

/// <summary>
///     Looks a public client address up in the operator's IP databases. A database file is read again when its
///     size or modification time changes; a file that is missing or unreadable is skipped with a warning, and a
///     change is always recorded, with or without network attributes.
/// </summary>
internal sealed class AuditNetworkLookup(
    AuditSettings settings,
    ILogger<AuditNetworkLookup> logger
)
{
    public const int MaximumValueLength = 128;
    private const int MaximumDatabaseTypeLength = 64;

    private readonly DatabaseFile[] _files =
        [.. settings.Network.Databases.Select(database => new DatabaseFile(database))];

    public AuditNetworkRecord? Find(IPAddress address)
    {
        if (_files.Length == 0 || !AuditNetworkAddresses.IsPublic(address))
            return null;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var attributes = new Dictionary<string, AuditNetworkAttributeRecord>(StringComparer.Ordinal);
        var sources = ImmutableList.CreateBuilder<AuditNetworkSourceRecord>();
        foreach (var file in _files)
        {
            var reader = file.Current(logger);
            if (reader is null ||
                (address.AddressFamily is AddressFamily.InterNetworkV6 && reader.Metadata.IPVersion == 4))
                continue;

            Dictionary<string, object>? entry;
            try
            {
                entry = reader.Find<Dictionary<string, object>>(address);
            }
            catch (Exception exception)
            {
                // Network attributes are optional: a damaged operator file must not block the change being recorded.
                logger.LogWarning(exception, "Audit IP database {Path} could not be read.", file.Settings.Path);
                continue;
            }

            if (entry is null)
                continue;
            int? source = null;
            foreach (var (name, raw) in AuditNetworkFormats.Attributes(file.Settings.Format!.Value, entry))
            {
                var value = AuditClientText.Clean(raw, MaximumValueLength);
                if (value is null || attributes.ContainsKey(name))
                    continue;
                source ??= AddSource(sources, file.Settings, reader.Metadata);
                attributes[name] = new AuditNetworkAttributeRecord(name, value, source.Value);
            }
        }

        return attributes.Count == 0
            ? null
            : new AuditNetworkRecord(
                [.. AuditNetworkAttributes.All.Where(attributes.ContainsKey).Select(name => attributes[name])],
                sources.ToImmutable());
    }

    private static int AddSource(
        ImmutableList<AuditNetworkSourceRecord>.Builder sources,
        AuditNetworkDatabaseSettings database,
        Metadata metadata)
    {
        sources.Add(
            new AuditNetworkSourceRecord(
                database.Provider,
                AuditClientText.Clean(metadata.DatabaseType, MaximumDatabaseTypeLength) ?? "unknown",
                DateTime.SpecifyKind(metadata.BuildDate, DateTimeKind.Utc),
                database.Attribution,
                database.AttributionUrl));
        return sources.Count - 1;
    }

    /// <summary>
    ///     One configured file and the reader of its last readable version. Files are read into memory, so a
    ///     replaced reader holds no file handle and is left to the garbage collector while lookups may still use it.
    /// </summary>
    private sealed class DatabaseFile(AuditNetworkDatabaseSettings settings)
    {
        private readonly Lock _gate = new();
        private State? _state;

        public AuditNetworkDatabaseSettings Settings { get; } = settings;

        public Reader? Current(ILogger logger)
        {
            var file = Target(new FileInfo(Settings.Path));
            var lastWriteUtc = file.Exists ? file.LastWriteTimeUtc : DateTime.MinValue;
            var length = file.Exists ? file.Length : -1;
            if (Volatile.Read(ref _state) is { } known && known.Is(lastWriteUtc, length))
                return known.Reader;

            lock (_gate)
            {
                if (_state is not { } current || !current.Is(lastWriteUtc, length))
                    Volatile.Write(ref _state, new State(lastWriteUtc, length, Load(file, logger) ?? _state?.Reader));
                return _state.Reader;
            }
        }

        /// <summary>
        ///     The file a symbolic link finally points to, so that a changed target, such as a Kubernetes volume
        ///     whose <c>..data</c> link is swapped, is noticed although the link itself does not change.
        /// </summary>
        private static FileInfo Target(FileInfo file)
        {
            try
            {
                return file.LinkTarget is not null &&
                       file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target
                    ? target
                    : file;
            }
            catch (IOException)
            {
                // A link loop or an unreadable link: the link's own state still notices a replaced link.
                return file;
            }
        }

        private Reader? Load(FileInfo file, ILogger logger)
        {
            if (!file.Exists)
            {
                logger.LogWarning(
                    "Audit IP database {Path} is missing; records use its last readable version, if any.",
                    Settings.Path);
                return null;
            }

            try
            {
                return new Reader(Settings.Path, FileAccessMode.Memory);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Audit IP database {Path} could not be loaded; records use its last readable version, if any.",
                    Settings.Path);
                return null;
            }
        }

        /// <summary>The file version last seen and the reader of the last readable version.</summary>
        private sealed record State(
            DateTime LastWriteUtc,
            long Length,
            Reader? Reader
        )
        {
            public bool Is(DateTime lastWriteUtc, long length) => LastWriteUtc == lastWriteUtc && Length == length;
        }
    }
}
