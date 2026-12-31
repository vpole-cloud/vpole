// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.WebServices.Domain;

/// <summary>The checks of an instance. A check that is null does not run.</summary>
public sealed record ProbeSpec(
    ProbeConfig? Startup,
    ProbeConfig? Liveness,
    ProbeConfig? Readiness
);

public sealed record ProbeConfig(
    ProbeAction Action,
    int InitialDelaySeconds,
    int PeriodSeconds,
    int TimeoutSeconds,
    int FailureThreshold,
    int SuccessThreshold
);

/// <summary>How a check asks the application.</summary>
[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(HttpProbe), typeof(TcpProbe), typeof(CommandProbe))]
public closed record ProbeAction;

public sealed record HttpProbe(
    string Path,
    string Port
) : ProbeAction;

public sealed record TcpProbe(
    string Port
) : ProbeAction;

/// <summary>Succeeds when the command ends with the exit code 0 inside the container.</summary>
public sealed record CommandProbe(
    ProcessArguments Command
) : ProbeAction;
