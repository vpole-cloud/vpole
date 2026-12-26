// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Audit.Application;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Audit;

[Collection(IntegrationTestCollection.Global2)]
public sealed class AuditRetentionReadApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Configure<AuditSettings>(settings => settings.RetentionDays = 42);

    [Theory]
    [InlineData("/api/v1/audit-records")]
    [InlineData("/api/v1/audit-records/resource?resourceType=pole%2Fsecret&resourceId=507f1f77bcf86cd799439011")]
    [InlineData("/api/v1/platform/audit-records")]
    public async Task Every_history_says_how_long_the_installation_keeps_records(string uri)
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var page = await Client.GetFromJsonAsync<JsonElement>(uri);

        Assert.Equal(42, page.GetProperty("retentionDays").GetInt32());
    }
}
