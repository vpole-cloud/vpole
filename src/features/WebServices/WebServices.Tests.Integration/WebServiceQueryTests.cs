// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Testing;
using Xunit;

namespace Pole.Features.WebServices.Tests.Integration;

[Collection(nameof(WebServicesMongoCollection))]
public sealed class WebServiceQueryTests(
    WebServicesMongoFixture fixture
) : IAsyncLifetime
{
    private CreateWebServicePlatform _platform = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        var group = await new ResourceGroupTestData(fixture.Database).CreateAsync(TestPlatformDefaults.TenantId);
        _platform = new CreateWebServicePlatform(group);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetList_FiltersBySearch_AndAppliesPagination()
    {
        using var services = WebServicesTestHost.Create(fixture, _platform);
        using var scope = services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        (await mediator.Send(WebServiceTestData.Create(_platform.GroupId, "api-alpha"))).AssertSuccess();
        (await mediator.Send(WebServiceTestData.Create(_platform.GroupId, "api-beta"))).AssertSuccess();
        var result = await mediator.Send(
            new GetWebServicesRequest
            {
                TenantId = TestPlatformDefaults.TenantId,
                Search = "beta",
                PageNumber = 1,
                PageSize = 1,
            });
        var page = result.AssertSuccess();
        var service = Assert.Single(page.Items);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal("api-beta", service.Name);
        Assert.Single(service.Deployments);
    }

    [Fact]
    public async Task GetList_OrdersPagesByNameAndExcludesOtherTenants()
    {
        var zed = Seed("zed", TestPlatformDefaults.TenantId);
        var alpha = Seed("alpha", TestPlatformDefaults.TenantId);
        var foreign = Seed("a-foreign", ObjectId.GenerateNewId().ToString());
        await fixture.WebServices.InsertManyAsync([zed, alpha, foreign]);
        using var services = WebServicesTestHost.Create(fixture, _platform);
        using var scope = services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        var request = new GetWebServicesRequest
            { TenantId = TestPlatformDefaults.TenantId, PageNumber = 1, PageSize = 1 };
        var first = (await mediator.Send(request)).AssertSuccess();
        var second = (await mediator.Send(request with { PageNumber = 2 })).AssertSuccess();
        Assert.Equal(2, first.TotalCount);
        Assert.Equal(alpha.Id, Assert.Single(first.Items).Id);
        Assert.Equal(zed.Id, Assert.Single(second.Items).Id);
    }

    [Fact]
    public async Task Scoped_reads_combine_tenant_and_group_for_similar_documents()
    {
        var tenant = TestPlatformDefaults.TenantId;
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var visible = Seed("api", tenant);
        var hidden = Seed("api", tenant, otherGroup);
        var foreign = Seed("api", ObjectId.GenerateNewId().ToString());
        await fixture.WebServices.InsertManyAsync([visible, hidden, foreign]);
        using var services = WebServicesTestHost.Create(fixture, _platform);
        using var scope = services.CreateScope();
        var load = scope.ServiceProvider.GetRequiredService<LoadVisibleWebServiceById>();
        var loadPage = scope.ServiceProvider.GetRequiredService<LoadWebServicePage>();
        var loadHistory = scope.ServiceProvider.GetRequiredService<LoadWebServiceReleaseHistory>();
        var selected = TenantReadScope.SelectedGroups(tenant, [_platform.GroupId]);
        var all = TenantReadScope.AllGroups(tenant);
        var none = TenantReadScope.SelectedGroups(tenant, []);

        Assert.Equal(visible.Id, (await load(selected, visible.Id))?.Id);
        Assert.Null(await load(selected, hidden.Id));
        Assert.Null(await load(selected, foreign.Id));
        Assert.Equal(hidden.Id, (await load(all, hidden.Id))?.Id);
        Assert.Null(await load(all, foreign.Id));
        Assert.Null(await load(none, visible.Id));
        Assert.Null(await loadHistory(new WebServiceReleaseHistoryQuery(selected, hidden.Id, 1, 10)));

        var page = await loadPage(new WebServiceListQuery(selected, "api", 1, 10));
        Assert.Equal(visible.Id, Assert.Single(page.Items).Id);
        Assert.Equal(1, page.TotalCount);
        var everything = await loadPage(new WebServiceListQuery(all, null, 1, 10));
        Assert.Equal(new[] { hidden.Id, visible.Id }.Order(), everything.Items.Select(item => item.Id).Order());
        Assert.Equal(2, everything.TotalCount);
        var nothing = await loadPage(new WebServiceListQuery(none, null, 1, 10));
        Assert.Empty(nothing.Items);
        Assert.Equal(0, nothing.TotalCount);
        var narrowedAway = await loadPage(new WebServiceListQuery(selected.Narrow(otherGroup), null, 1, 10));
        Assert.Empty(narrowedAway.Items);
        Assert.Equal(0, narrowedAway.TotalCount);
    }

    private WebService Seed(string name, string tenantId, string? groupId = null) => WebServiceFactory.Create(
        name,
        tenantId,
        groupId ?? _platform.GroupId,
        _platform.IsolationScopeId,
        WebServiceTestData.Spec().ToDomain(),
        WebServiceExposure.Create(),
        WebServiceFactory.DefaultOptions);
}
