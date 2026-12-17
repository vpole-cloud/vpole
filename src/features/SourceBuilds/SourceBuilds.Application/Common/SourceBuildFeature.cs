// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.SourceBuilds.Application.Common;

public static class SourceBuildFeature
{
    /// <summary>
    ///     The stable named type of the WebService a configuration builds for. SourceBuilds does not reference
    ///     WebServices, so requests and realtime subscriptions locate the WebService's group through this named type.
    /// </summary>
    public const string WebServiceType = "pole/web-service";
}
