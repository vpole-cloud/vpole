// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Observation;

public enum ObservationPart
{
    Watch,
    Sample,
    LeaseRenewal,
}

/// <summary>An observation ended because one of its parts failed. A normal end throws nothing.</summary>
/// <param name="part">The part that failed first; the others only stop with it.</param>
/// <param name="cause">Null when the session reported the failure as a result.</param>
public sealed class ObservationFailedException(
    ObservationPart part,
    Exception? cause = null
) : Exception("A part of the observation failed.", cause)
{
    public ObservationPart Part { get; } = part;
}
