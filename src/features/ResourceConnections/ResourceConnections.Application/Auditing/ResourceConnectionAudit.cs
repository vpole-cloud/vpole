// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceConnections.Application.Auditing;

/// <summary>
///     Audit actions of resource connections. A record names the source and destination resources first, so it
///     appears on both resource timelines, and the connection last. A resource that is no longer registered is
///     named by its ID.
/// </summary>
internal static class ResourceConnectionAudit
{
    public const string Namespace = "pole/resource-connection";
    public const string Created = Namespace + ".created";
    public const string DeletionRequested = Namespace + ".deletion-requested";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(DeletionRequested, AuditVisibility.ResourceReaders, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    /// <summary>
    ///     A record of <paramref name="actionId" /> for <paramref name="connection" />, naming its source and
    ///     destination from <paramref name="resources" />. A connection of a resource to itself names it once.
    /// </summary>
    public static AppendTenantAuditRecordRequest Record(
        ResourceConnection connection,
        string actionId,
        AuditActor actor,
        IReadOnlyCollection<RegisteredResource> resources) => new(
        connection.TenantId,
        actionId,
        actor,
        [
            .. new[]
                {
                    Resource(connection.SourceResourceTypeId, connection.SourceResourceId, resources),
                    Resource(connection.DestinationResourceTypeId, connection.DestinationResourceId, resources),
                }
                .DistinctBy(subject => (subject.Type, subject.Id)),
            new AuditSubject(Namespace, connection.Id, connection.Name, null),
        ],
        []);

    private static AuditSubject Resource(
        string type,
        string id,
        IReadOnlyCollection<RegisteredResource> resources)
    {
        var registered = resources.FirstOrDefault(item =>
            item.ResourceTypeId.Value == type && item.ResourceId == id);
        return new AuditSubject(type, id, registered?.DisplayName ?? id, registered?.ResourceGroupId);
    }
}
