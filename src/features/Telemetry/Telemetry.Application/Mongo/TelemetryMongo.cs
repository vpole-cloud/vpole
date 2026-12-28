// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Telemetry.Application.Mongo;

internal static class TelemetryCollections
{
    internal const string Destinations = "TelemetryDestinations";
    internal const string Bindings = "TelemetryBindings";
    internal const string GroupDefaults = "TelemetryGroupDefaults";
    internal const string ExporterSchedules = "TelemetryExporterSchedules";
    internal const string DeliveryCheckpoints = "TelemetryDeliveryCheckpoints";
    internal const string DestinationDeliveries = "TelemetryDestinationDeliveries";
    internal const string SendersWithoutHeader = "TelemetrySendersWithoutHeader";
}

internal static class TelemetryIndexes
{
    internal const string DestinationName = "UX_TelemetryDestinations_Tenant_Name";
}
