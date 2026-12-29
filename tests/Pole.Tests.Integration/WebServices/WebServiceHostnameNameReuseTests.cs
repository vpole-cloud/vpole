// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Domains.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints.Hostnames;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>Hostname changes name the service, and only the service that was authorized may be changed.</summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceHostnameNameReuseTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private bool _reuse;

    protected override void ConfigureServices(IServiceCollection services)
    {
        var registered = services.Last(item => item.ServiceType == typeof(LoadWebServiceById));
        services.Add(
            new ServiceDescriptor(
                typeof(LoadWebServiceById),
                provider =>
                {
                    var load = (LoadWebServiceById)registered.ImplementationFactory!(provider);
                    LoadWebServiceById reusing = async (
                        tenantId, id,
                        ct) =>
                    {
                        if (_reuse)
                            await GiveTheNameToAnotherServiceAsync(id, ct);
                        return await load(tenantId, id, ct);
                    };
                    return reusing;
                },
                registered.Lifetime));
    }

    /// <summary>A command that names its service reads the authorized ID of the actor of the scope.</summary>
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
    }

    [Fact]
    public async Task Hostname_changes_do_not_reach_the_service_that_took_the_name()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name, "reused").ToCommand()))
            .AssertSuccess();
        var generated = await Bindings.Find(item => item.ResourceId == created.WebServiceId).SingleAsync();
        _reuse = true;

        var added = (await Mediator.Send(
            new AddWebServiceHostnameRequest(
                "reused",
                new AddWebServiceHostnameBody(ObjectId.GenerateNewId().ToString(), "api", "api-hostname"),
                Data.TenantId,
                Data.User))).AssertHandlerOutcome();
        var removed = (await Mediator.Send(
                new DeleteWebServiceHostnameRequest("reused", generated.Id, Data.TenantId, Data.User)))
            .AssertHandlerOutcome();

        foreach (var value in new[] { added.Value, removed.Value })
            Assert.Equal(new WebServiceNameNotFound("reused"), Assert.IsType<WebServiceHostnameError>(value).Value);
        Assert.Equal(generated.Id, (await Bindings.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Id);
        Assert.Equal(
            1,
            (await Fixture.Database.WebServices().Find(item => item.TenantId == Data.TenantId).SingleAsync())
            .ActiveRevision);
    }

    private IMongoCollection<HostnameBinding> Bindings =>
        Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings");

    private async Task GiveTheNameToAnotherServiceAsync(string id, CancellationToken ct)
    {
        var services = Fixture.Database.WebServices();
        var original = await services.Find(item => item.Id == id).SingleAsync(ct);
        await services.DeleteOneAsync(item => item.Id == id, ct);
        await services.InsertOneAsync(
            original with { Id = ObjectId.GenerateNewId().ToString() },
            cancellationToken: ct);
    }
}
