// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Migrations;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global3)]
public sealed class WebServiceSpecValidationApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Create_and_update_reject_out_of_schema_specs_before_any_persisted_side_effects()
    {
        await ApplyCurrentWebServiceSchema();
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var body = Data.CreateWebServiceRequest(group.Name).Body with { Exposure = WebServiceExposureMode.Private };
        using var createdResponse = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        Assert.Equal(HttpStatusCode.Accepted, createdResponse.StatusCode);
        var created = (await createdResponse.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!;
        var original = await Fixture.Database.WebServices().Find(item => item.Id == created.Id).SingleAsync();
        var writes = await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty);
        var releases = await Fixture.Database
            .WebServiceReleases()
            .CountDocumentsAsync(item => item.WebServiceId == created.Id);

        foreach (var (spec, field) in InvalidSpecs(body.Spec))
        {
            using var create = await Client.PostAsJsonAsync(
                "/api/v1/web-services",
                body with { Name = "invalid-spec", Spec = spec });
            await AssertValidationError(create, "Spec." + field);
            using var update = await Client.PutAsJsonAsync(
                "/api/v1/web-services/web-api",
                new UpdateWebServiceRequestBody(spec, body.Tags, body.Exposure, Replicas: 2));
            await AssertValidationError(update, "Spec." + field);
        }

        var current = await Fixture.Database.WebServices().Find(item => item.Id == original.Id).SingleAsync();
        Assert.Equal(original.ToBsonDocument(), current.ToBsonDocument());
        Assert.Equal(
            1,
            await Fixture.Database.WebServices().CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(
            writes,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
        Assert.Equal(
            releases,
            await Fixture.Database.WebServiceReleases().CountDocumentsAsync(item => item.WebServiceId == created.Id));
    }

    [Fact]
    public async Task Create_accepts_only_technical_names()
    {
        await ApplyCurrentWebServiceSchema();
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var body = Data.CreateWebServiceRequest(group.Name).Body with { Exposure = WebServiceExposureMode.Private };

        foreach (var name in new[]
                 {
                     "", "My App", "Api", "api_v1", "api.v1", "a/b", "..", "-api", "api-", "1api", "api\n",
                     new string('a', 31),
                 })
        {
            using var refused = await Client.PostAsJsonAsync("/api/v1/web-services", body with { Name = name });
            await AssertValidationError(refused, "Name");
        }

        Assert.Equal(
            0,
            await Fixture.Database.WebServices().CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        using var accepted = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            body with { Name = new string('a', 30) });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
    }

    [Fact]
    public async Task Persisted_probe_boundaries_are_accepted_on_create_and_update()
    {
        await ApplyCurrentWebServiceSchema();
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var probe = new ProbeConfigDto(300, 120, 60, 10, 1, new HttpProbeDto("/" + new string('a', 199), "65535"));
        var spec = TestData.ValidWebServiceSpec() with
        {
            Probes = new ProbeSpecDto(probe, probe, probe with { SuccessThreshold = 10 }),
            Metrics = new WebServiceMetricsDto(9090),
        };
        var body = Data.CreateWebServiceRequest(group.Name).Body with
        {
            Spec = spec.ToCommand(),
            Exposure = WebServiceExposureMode.Private,
        };
        using var response = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!;
        var updatedSpec = spec with { Probes = spec.Probes with { Startup = probe with { FailureThreshold = 1 } } };
        using var updated = await Client.PutAsJsonAsync(
            "/api/v1/web-services/web-api",
            new UpdateWebServiceRequestBody(updatedSpec.ToCommand(), body.Tags, body.Exposure, Replicas: 2));
        Assert.Equal(HttpStatusCode.Accepted, updated.StatusCode);
        var saved = await Fixture.Database.WebServices().Find(item => item.Id == created.Id).SingleAsync();
        Assert.Equal(new WebServiceMetrics(9090, "/metrics"), saved.Spec.Metrics);
        Assert.Equal(new HttpProbe("/" + new string('a', 199), "65535"), saved.Spec.Probes.Startup!.Action);
        Assert.Equal(1, saved.Spec.Probes.Startup.FailureThreshold);
        Assert.Equal(10, saved.Spec.Probes.Readiness!.SuccessThreshold);
    }

    /// <summary>The console sends the whole specification back, so an unchanged one must not start a release.</summary>
    [Fact]
    public async Task Service_with_every_kind_of_probe_and_a_worker_are_saved_as_they_were_read()
    {
        await ApplyCurrentWebServiceSchema();
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var times = new ProbeConfigDto(0, 10, 1, 3, 1);
        var spec = TestData.ValidWebServiceSpec() with
        {
            Probes = new ProbeSpecDto(
                times with { Http = new HttpProbeDto("/health", "8080") },
                times with { Tcp = new TcpProbeDto("1883") },
                times with { Command = ["cat", "/tmp/ready"] }),
            Command = ["node", "--enable-source-maps"],
            Args = ["worker.js", "--price=5$", "first\nsecond"],
            UserId = 1000,
        };
        var body = Data.CreateWebServiceRequest(group.Name).Body with
        {
            Spec = spec.ToCommand(),
            Exposure = WebServiceExposureMode.Private,
        };
        using var response = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.Id;

        var first = await SaveAsReadAsync();
        Assert.Equal(spec.Probes.Readiness!.Command!, first.Spec.Probes.Readiness!.Command!);
        Assert.Equal(spec.Command!, first.Spec.Command!);
        Assert.Equal(spec.Args!, first.Spec.Args!);
        Assert.Equal(1000, first.Spec.UserId);

        await PutAsync(
            first.Spec with
            {
                Probes = new ProbeSpecDto(),
                Config = first.Spec.Config with { PortMappings = [] },
            });
        var worker = await SaveAsReadAsync();
        Assert.Equal(new ProbeSpecDto(), worker.Spec.Probes);
        Assert.Empty(worker.Spec.Config.PortMappings);
        return;

        async Task<WebServiceDto> SaveAsReadAsync()
        {
            var read = (await Client.GetFromJsonAsync<WebServiceDto>($"/api/v1/web-services/{id}"))!;
            var before = await StateAsync();
            await PutAsync(read.Spec);
            Assert.Equal(before, await StateAsync());
            return read;
        }

        async Task PutAsync(WebServiceSpecDto value)
        {
            using var saved = await Client.PutAsJsonAsync(
                "/api/v1/web-services/web-api",
                new UpdateWebServiceRequestBody(value.ToCommand(), body.Tags, body.Exposure, body.Replicas));
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        }

        async Task<(long Revision, long Releases)> StateAsync() => (
            (await Fixture.Database.WebServices().Find(item => item.Id == id).SingleAsync()).Revision,
            await Fixture.Database.WebServiceReleases().CountDocumentsAsync(item => item.WebServiceId == id));
    }

    private async Task ApplyCurrentWebServiceSchema()
    {
        await new WebServiceSchemaValidationMigration().Up(Fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(Fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(Fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(Fixture.Database);
    }

    private static async Task AssertValidationError(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("errors").TryGetProperty(field, out _), field);
    }

    private static IEnumerable<(WebServiceCommandSpec Spec, string Field)> InvalidSpecs(WebServiceCommandSpec spec)
    {
        foreach (var phase in new[] { "Startup", "Liveness", "Readiness" })
        {
            var valid = spec.Probes.Startup!;
            foreach (var (probe, field) in InvalidProbes(valid))
                yield return (spec with { Probes = ChangeProbe(spec.Probes, phase, probe) }, $"Probes.{phase}.{field}");
            foreach (var probe in new[] { valid with { Http = null }, valid with { Tcp = new TcpProbeDto("8080") } })
                yield return (spec with { Probes = ChangeProbe(spec.Probes, phase, probe) }, "Probes." + phase);
        }

        yield return (spec with { Metrics = new WebServiceMetricsDto(0) }, "Metrics.Port");
        yield return (spec with { Metrics = new WebServiceMetricsDto(9090, "metrics") }, "Metrics.Path");
        yield return (spec with { Command = [] }, "Command");
        yield return (spec with { Args = [] }, "Args");
        yield return (spec with { UserId = 0 }, "UserId");
        yield return (spec with { Probes = null! }, "Probes");
        yield return (spec with { Config = null! }, "Config");
        yield return (spec with { Image = spec.Image! with { Server = new string('a', 256) } }, "Image.Server");
        yield return (spec with { Image = spec.Image! with { Name = new string('a', 256) } }, "Image.Name");
        yield return (spec with { Image = spec.Image! with { Tag = new string('a', 101) } }, "Image.Tag");
        yield return (spec with { Config = spec.Config with { PortMappings = null! } }, "Config.PortMappings");
        yield return (spec with { Config = spec.Config with { PortMappings = [null!] } }, "Config.PortMappings[0]");

        var port = spec.Config.PortMappings[0];
        foreach (var (mapping, field) in new (PortMappingDto Mapping, string Field)[]
                 {
                     (port with { ServicePort = 0 }, "ServicePort"),
                     (port with { ServicePort = 65536 }, "ServicePort"),
                     (port with { TargetPort = "" }, "TargetPort"),
                     (port with { TargetPort = new string('a', 11) }, "TargetPort"),
                     (port with { Protocol = "tcp" }, "Protocol"),
                     (port with { Protocol = null! }, "Protocol"),
                     (port with { Name = null! }, "Name"),
                 })
            yield return (spec with { Config = spec.Config with { PortMappings = [mapping] } },
                "Config.PortMappings[0]." + field);
    }

    private static ProbeSpecDto ChangeProbe(
        ProbeSpecDto probes,
        string phase,
        ProbeConfigDto value) => phase switch
    {
        "Startup" => probes with { Startup = value },
        "Liveness" => probes with { Liveness = value },
        "Readiness" => probes with { Readiness = value },
        _ => throw new ArgumentOutOfRangeException(nameof(phase)),
    };

    private static IEnumerable<(ProbeConfigDto Probe, string Field)> InvalidProbes(ProbeConfigDto probe)
    {
        var http = probe.Http!;
        foreach (var path in new[] { "", "health", "/" + new string('a', 200) })
            yield return (probe with { Http = http with { Path = path } }, "Http.Path");
        foreach (var port in new[] { "", "http", "0", "65536" })
        {
            yield return (probe with { Http = http with { Port = port } }, "Http.Port");
            yield return (probe with { Http = null, Tcp = new TcpProbeDto(port) }, "Tcp.Port");
        }

        yield return (probe with { Http = null, Command = [] }, "Command");
        yield return (probe with { Http = null, Command = [" ", "--ready"] }, "Command");
        yield return (probe with { InitialDelaySeconds = -1 }, "InitialDelaySeconds");
        yield return (probe with { InitialDelaySeconds = 301 }, "InitialDelaySeconds");
        yield return (probe with { PeriodSeconds = 0 }, "PeriodSeconds");
        yield return (probe with { PeriodSeconds = 121 }, "PeriodSeconds");
        yield return (probe with { TimeoutSeconds = 0 }, "TimeoutSeconds");
        yield return (probe with { TimeoutSeconds = 61 }, "TimeoutSeconds");
        yield return (probe with { FailureThreshold = 0 }, "FailureThreshold");
        yield return (probe with { FailureThreshold = 11 }, "FailureThreshold");
        yield return (probe with { SuccessThreshold = 0 }, "SuccessThreshold");
        yield return (probe with { SuccessThreshold = 11 }, "SuccessThreshold");
    }
}
