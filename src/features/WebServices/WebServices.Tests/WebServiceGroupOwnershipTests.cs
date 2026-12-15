// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Multitenancy.Primitives;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceGroupOwnershipTests
{
    [Fact]
    public void A_web_service_is_owned_by_its_resource_group()
    {
        var service = Service();

        IResourceGroupOwned owned = service;
        Assert.Equal(service.ResourceGroupId, owned.ResourceGroupId);
        Assert.Equal(service.TenantId, owned.TenantId);
    }

    [Fact]
    public void A_replacement_cannot_move_the_service_to_another_group()
    {
        var service = Service();
        var moved = service with { ResourceGroupId = ObjectId.GenerateNewId().ToString() };

        var error = Assert.Throws<InvalidOperationException>(() =>
            WebServicePersistenceGuards.EnsureSameIdentity(service, moved));
        Assert.Contains("resource group", error.Message);
        WebServicePersistenceGuards.EnsureSameIdentity(service, service with { Tags = ["changed"] });
    }

    private static WebService Service() => WebServiceFactory.Create(
        "web-api",
        WebServiceTestData.TenantId,
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        WebServiceTestData.CreateSpec().ToDomain(),
        WebServiceExposure.Create(),
        WebServiceFactory.DefaultOptions);
}
