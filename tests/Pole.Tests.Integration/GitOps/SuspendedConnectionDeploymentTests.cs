// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What a web service cannot do while its variables use a suspended connection.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class SuspendedConnectionDeploymentTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    /// <summary>The console says so beside the variables of a suspended connection.</summary>
    [Fact]
    public async Task A_service_with_variables_of_a_suspended_connection_is_not_deployed_again_until_the_restore()
    {
        var service = await ConnectedServiceAsync();
        var connection = Assert.Single(await ConnectionsAsync());
        var change = Data.UpdateWebService(service.Name, service.Spec.ToDto(), service.Exposure.Mode, seen: service);
        (await SendAsync(
            change with
            {
                Spec = change.Spec with
                {
                    Config = change.Spec.Config with
                    {
                        ConnectionEnvironmentReferences
                        = ImmutableDictionary<string, WebServiceConnectionValue>.Empty.Add(
                            "STORAGE_HOST",
                            new WebServiceConnectionValue(connection.Name, "Host")),
                    },
                },
            })).AssertSuccess();
        await DeleteInstanceAsync();

        var refused = Assert.IsType<WebServiceDependencyUnavailable>(
            Assert.IsType<RedeployWebServiceError>((await DeployAgainAsync(service)).Value).Value);
        Assert.Equal(
            connection.Id,
            Assert.IsType<ResourceConnectionReferencesUnavailable>(refused.Cause.Value).ConnectionId);

        await RestoreInstanceAsync();
        Assert.IsType<RedeployWebServiceResponse>((await DeployAgainAsync(service)).Value);
    }

    private async Task<RedeployWebServiceOutcome> DeployAgainAsync(WebService service)
    {
        var current = await WebServices.Find(item => item.Id == service.Id).SingleAsync();
        return Assert.IsType<RedeployWebServiceOutcome>(
            (await SendAsync(
                new RedeployWebServiceRequest(service.Name, Data.TenantId, Data.User, current.ActiveRevision))).Value);
    }
}
