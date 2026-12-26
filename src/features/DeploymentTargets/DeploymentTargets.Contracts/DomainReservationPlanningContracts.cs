// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>
///     <see cref="AlreadyReserved" /> has the meaning of
///     <see cref="DomainReservationTargetPlanningRequest.AlreadyReserved" />.
/// </summary>
public sealed record OnlyDomainReservationTargetRequest(
    string TenantId,
    bool AlreadyReserved
);

/// <summary>The cluster of this installation for a declared domain zone, or null when it cannot take the zone now.</summary>
public delegate Task<DeploymentTargetLookupDto?> ResolveOnlyDomainReservationTarget(
    OnlyDomainReservationTargetRequest request,
    CancellationToken cancellationToken = default);

/// <summary>
///     The target of a declared domain zone. <see cref="AlreadyReserved" /> says that the zone exists. It and its
///     hostnames keep working while the cluster takes no new workloads.
/// </summary>
public sealed record DomainReservationTargetPlanningRequest(
    string TenantId,
    string DeploymentTargetId,
    bool AlreadyReserved
);

public sealed record DomainReservationTargetPlanningSnapshot(
    DomainReservationTargetPlanningRequest Request,
    long TargetRevision,
    DeploymentTargetPublicIngressDto PublicIngress
);

public sealed record DomainReservationTargetPlanningUnavailable(
    DeploymentTargetDomainReservationAdmissionError Error
);

public union ResolveDomainReservationTargetPlanningSnapshotOutcome(
    DomainReservationTargetPlanningSnapshot,
    DomainReservationTargetPlanningUnavailable);

public delegate Task<ResolveDomainReservationTargetPlanningSnapshotOutcome>
    ResolveDomainReservationTargetPlanningSnapshot(
        DomainReservationTargetPlanningRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);

public sealed record DomainReservationTargetPlanningFenced;

public sealed record DomainReservationTargetPlanningChanged;

public union FenceDomainReservationTargetPlanningSnapshotOutcome(
    DomainReservationTargetPlanningFenced,
    DomainReservationTargetPlanningChanged);

public delegate Task<FenceDomainReservationTargetPlanningSnapshotOutcome> FenceDomainReservationTargetPlanningSnapshot(
    DomainReservationTargetPlanningSnapshot request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
