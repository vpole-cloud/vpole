// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Auditing;

/// <summary>
///     Audit actions of SeaweedFS instances and buckets. A bucket record names the bucket and then its instance,
///     so it also appears on the instance timeline. Access keys, secret keys and connection details are never
///     recorded; credential reads and rotations are visible to Administrators only.
/// </summary>
internal static class SeaweedFSAudit
{
    public const string Namespace = "pole/seaweedfs";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string Restored = Namespace + ".restored";
    public const string ErasureRequested = Namespace + ".erasure-requested";
    public const string Purged = Namespace + ".purged";
    public const string CredentialsRead = Namespace + ".credentials-read";

    public const string BucketNamespace = "pole/seaweedfs-bucket";
    public const string BucketCreated = BucketNamespace + ".created";
    public const string BucketDeletionRequested = BucketNamespace + ".deletion-requested";
    public const string BucketRestored = BucketNamespace + ".restored";
    public const string BucketErasureRequested = BucketNamespace + ".erasure-requested";
    public const string BucketPurged = BucketNamespace + ".purged";
    public const string BucketCredentialsRotated = BucketNamespace + ".credentials-rotated";
    public const string BucketCredentialsRead = BucketNamespace + ".credentials-read";

    /// <summary>The retention job that purges deleted instances and buckets.</summary>
    public const string RetentionComponent = "pole/seaweedfs-retention";

    public const string ModeField = "mode";
    public const string StorageSizeField = "storage.sizeGb";
    public const string StorageProfileField = "storage.profile";
    public const string ComputeProfileField = "computeProfile";
    public const string MetadataField = "metadata";
    public const string TagsField = "tags";
    public const string VersionField = "version";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(
                Created,
                AuditVisibility.ResourceReaders,
                [ModeField, StorageSizeField, StorageProfileField, ComputeProfileField, MetadataField]),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(DeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Restored, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(ErasureRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Purged, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(CredentialsRead, AuditVisibility.Administrators, []),
        ]);

    public static TenantAuditActions BucketActions { get; } = new(
        BucketNamespace,
        [
            new TenantAuditAction(BucketCreated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BucketDeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BucketRestored, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BucketErasureRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BucketPurged, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BucketCredentialsRotated, AuditVisibility.Administrators, [VersionField]),
            new TenantAuditAction(BucketCredentialsRead, AuditVisibility.Administrators, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    /// <summary>A record of a command. The scope supplies its actor.</summary>
    public static ActorAuditEntry Entry(
        SeaweedFSService service,
        string actionId,
        IReadOnlyList<AuditChange> changes) => new(actionId, [Subject(service)], changes);

    public static AuditActor Retention { get; } = new AuditSystemActor(RetentionComponent);

    public static AppendTenantAuditRecordRequest Record(
        SeaweedFSService service,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange>? changes = null) => new(
        service.TenantId,
        actionId,
        actor,
        [Subject(service)],
        changes ?? []);

    public static AppendTenantAuditRecordRequest BucketRecord(
        SeaweedFSService service,
        SeaweedFSBucket bucket,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange>? changes = null) => new(
        service.TenantId,
        actionId,
        actor,
        [new AuditSubject(BucketNamespace, bucket.Id, bucket.Name, service.ResourceGroupId), Subject(service)],
        changes ?? []);

    /// <summary>The fixed configuration of a new instance, with profiles named by display name.</summary>
    public static IReadOnlyList<AuditChange> CreationChanges(
        SeaweedFSService created,
        string storageProfile,
        string computeProfile) =>
    [
        AuditChange.WithValues(ModeField, null, created.Spec.Mode.ToString()),
        AuditChange.WithValues(
            StorageSizeField,
            null,
            created.Spec.Storage.SizeGb.ToString(CultureInfo.InvariantCulture)),
        AuditChange.WithValues(StorageProfileField, null, storageProfile),
        AuditChange.WithValues(ComputeProfileField, null, computeProfile),
        AuditChange.WithValues(MetadataField, null, Metadata(created.Spec.Metadata)),
    ];

    /// <summary>Tags are the only configuration that changes after creation; they are recorded by name.</summary>
    public static IReadOnlyList<AuditChange> TagChanges(SeaweedFSService before, SeaweedFSService after) =>
        before.Tags.SetEquals(after.Tags) ? [] : [AuditChange.Named(TagsField)];

    public static IReadOnlyList<AuditChange> RotationChanges(long previousVersion) =>
    [
        AuditChange.WithValues(
            VersionField,
            previousVersion.ToString(CultureInfo.InvariantCulture),
            checked(previousVersion + 1).ToString(CultureInfo.InvariantCulture)),
    ];

    private static string Metadata(SeaweedFSMetadata metadata) => metadata switch
    {
        EmbeddedSeaweedFSMetadata => "embedded",
        DedicatedPostgresSeaweedFSMetadata => "dedicated-postgresql",
        ExistingPostgresSeaweedFSMetadata => "existing-postgresql",
        _ => throw new InvalidOperationException($"Unknown SeaweedFS metadata '{metadata.GetType().Name}'."),
    };

    private static AuditSubject Subject(SeaweedFSService service) => new(
        Namespace,
        service.Id,
        service.Name,
        service.ResourceGroupId);
}
