// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Tests;

internal static class AuditTestData
{
    public const string TenantId = "507f1f77bcf86cd799439011";
    public const string ActionId = "pole/test-resource.updated";
    public const string SecretActionId = "pole/test-resource.secret-read";

    public static TenantAuditActions Actions { get; } = new(
        "pole/test-resource",
        [
            new TenantAuditAction(ActionId, AuditVisibility.ResourceReaders, ["image.tag", "replicas"]),
            new TenantAuditAction(SecretActionId, AuditVisibility.Administrators, []),
        ]);

    public const string PlatformActionId = "pole/test-target.updated";

    public static TenantAuditActionCatalog Catalog() => new([Actions]);

    public static PlatformAuditActions PlatformActions { get; } = new(
        "pole/test-target",
        [new PlatformAuditAction(PlatformActionId, ["displayName"])]);

    public static PlatformAuditActionCatalog PlatformCatalog() => new([PlatformActions]);

    public static AppendPlatformAuditRecordRequest PlatformRequest(
        IReadOnlyList<AuditChange>? changes = null,
        IReadOnlyList<AuditSubject>? subjects = null) => new(
        PlatformActionId,
        new AuditUserActor("admin-1", "admin@example.test"),
        subjects ?? [new AuditSubject("pole/test-target", "507f1f77bcf86cd799439014", "lab", null)],
        changes ?? []);

    public static AuditSubject Subject(string id = "507f1f77bcf86cd799439012") => new(
        "pole/test-resource",
        id,
        "orders",
        "507f1f77bcf86cd799439013");

    public static AppendTenantAuditRecordRequest Request(
        IReadOnlyList<AuditChange>? changes = null,
        AuditActor? actor = null,
        IReadOnlyList<AuditSubject>? subjects = null,
        string actionId = ActionId) => new(
        TenantId,
        actionId,
        actor ?? new AuditUserActor("user-1", "user@example.test"),
        subjects ?? [Subject()],
        changes ?? []);

    public static AuditRecordStamp Stamp { get; } = new(
        "507f1f77bcf86cd799439099",
        new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc),
        new DateTime(2027, 12, 9, 10, 0, 0, DateTimeKind.Utc),
        "0af7651916cd43dd8448eb211c80319c",
        "corr-1",
        null);
}
