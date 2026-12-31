// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Application.Configuration;

namespace Pole.Features.WebServices.Application.Declarations;

public enum WebServiceDeclarationError
{
    ExplicitAdoptionRequired,
    ResourceDeleting,
    DeploymentTargetUnavailable,
    PreparedPlacementIdentityUnavailable,
    ImmutablePlacementChange,
    PreparedResourceUnavailable,
    ComputeProfileUnavailable,
    QuotaUnavailable,
    ResourceGroupUnavailable,
    ExpectedRevisionConflict,
    ResourceRegistrationUnavailable,
    PlacementUnavailable,
    PlacementChanged,
    ConnectedPortRemoved,
    SecretUnavailable,
    PublicIngressUnavailable,
    KeptConnectionConflict,
    UnexpectedOperation,
}

public sealed record WebServiceDeclarationRejected(
    WebServiceDeclarationError Reason
) : IDeclarationFailure;

public sealed record WebServiceSecretReferenceRejected(
    ConsumerSecretReferenceUnavailable Error
) : IDeclarationFailure;

public sealed record WebServiceDependencyRejected(
    WebServiceDependencyUnavailable Error
) : IDeclarationFailure;
