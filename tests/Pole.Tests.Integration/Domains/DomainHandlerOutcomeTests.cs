// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Domains.Application.DomainZones;
using Pole.Features.Domains.Application.Endpoints;
using Pole.Features.Domains.Contracts;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Domains;

public sealed class DomainHandlerOutcomeTests
{
    [Fact]
    public async Task List_wraps_tenant_scoped_snapshots_in_its_request_outcome()
    {
        const string tenantId = "507f1f77bcf86cd799439011";
        string? receivedTenantId = null;
        LoadTenantDomainZones loadZones = (requestedTenantId, _) =>
        {
            receivedTenantId = requestedTenantId;
            return Task.FromResult<IReadOnlyList<TenantDomainZoneSnapshot>>([]);
        };
        var handler = new GetDomainZonesHandler(loadZones, null!, null!);

        var outcome = await handler.HandleAsync(new GetDomainZonesRequest(tenantId));

        var zones = outcome switch
        {
            IReadOnlyList<DomainZoneListItemDto> value => value,
            _ => throw new XunitException("Expected the domain-zone list outcome."),
        };
        Assert.Empty(zones);
        Assert.Equal(tenantId, receivedTenantId);
    }
}
