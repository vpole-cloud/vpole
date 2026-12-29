// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>The API and a manifest accept and refuse the same names and routes of a new app.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionNameRuleTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly IReadOnlyDictionary<string, bool> Names = new Dictionary<string, bool>
    {
        ["a"] = true,
        ["orders-2"] = true,
        ["orders--worker"] = true,
        [new string('a', FunctionAppName.MaximumLength)] = true,
        [""] = false,
        ["1orders"] = false,
        ["-orders"] = false,
        ["orders-"] = false,
        ["Orders"] = false,
        ["orders_1"] = false,
        ["ord\u0435rs"] = false, // A Cyrillic letter that looks like "e".
        [new string('a', FunctionAppName.MaximumLength + 1)] = false,
    };

    private static readonly IReadOnlyDictionary<string, bool> Routes = new Dictionary<string, bool>
    {
        ["abc"] = true,
        ["orders-2"] = true,
        ["api-orders"] = true,
        [new string('a', FunctionRoute.MaximumLength)] = true,
        [""] = false,
        ["ab"] = false,
        ["1orders"] = false,
        ["orders-"] = false,
        ["Orders"] = false,
        ["orders/new"] = false,
        ["api"] = false,
        ["functions"] = false,
        ["health"] = false,
        ["internal"] = false,
        ["_pole"] = false,
        [new string('a', FunctionRoute.MaximumLength + 1)] = false,
    };

    [Fact]
    public void Api_follows_the_rules()
    {
        var validator = new CreateFunctionAppRequestBodyValidator();

        foreach (var (name, valid) in Names)
            AssertRefused(name, valid, Body(name, "orders"), nameof(CreateFunctionAppRequestBody.Name));
        foreach (var (route, valid) in Routes)
            AssertRefused(route, valid, Body("orders", route), nameof(CreateFunctionAppRequestBody.FunctionRoute));

        void AssertRefused(
            string value,
            bool valid,
            CreateFunctionAppRequestBody body,
            string field)
        {
            var fields = validator.Validate(body).Errors.Select(error => error.PropertyName).ToArray();
            Assert.True(fields.SequenceEqual(valid ? [] : [field]), $"'{value}': {string.Join(", ", fields)}");
        }
    }

    [Fact]
    public void Manifests_follow_the_rules()
    {
        var compiler = new ManifestCompiler(
            new DeclarativeProviderRegistry(Services.GetServices<IDeclarativeResourceProvider>()));

        foreach (var (name, valid) in Names)
            AssertRefused(name, valid, Manifest(name, "orders"), "metadata.name");
        foreach (var (route, valid) in Routes)
            AssertRefused(route, valid, Manifest("orders", route), "spec.functionRoute");

        void AssertRefused(
            string value,
            bool valid,
            string manifest,
            string field)
        {
            var fields = compiler.Compile([new ManifestFile("function.yaml", manifest)])
                .Diagnostics
                .Select(diagnostic => diagnostic.Field)
                .ToArray();
            Assert.True(fields.SequenceEqual(valid ? [] : [field]), $"'{value}': {string.Join(", ", fields)}");
        }
    }

    private static CreateFunctionAppRequestBody Body(string name, string route) => new(
        name,
        route,
        "507f1f77bcf86cd799439011",
        new FunctionRevisionRequest(
            new FunctionImageRequest("registry.example", "team/functions", "v1"),
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, FunctionSecretReference>.Empty),
            new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
            [
                new FunctionHandlerRequest(
                    "webhook",
                    1,
                    new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
            ]),
        []);

    private static string Manifest(string name, string route) => JsonSerializer.Serialize(
        new
        {
            apiVersion = "gitops.vpole.cloud/v1alpha1",
            kind = "FunctionApp",
            metadata = new { name },
            spec = new
            {
                resourceGroup = "demo",
                functionRoute = route,
                placement = new { computeProfile = "small" },
                image = new { server = "registry.example", name = "team/functions", tag = "v1" },
                resources = new
                {
                    requests = new { cpuMillis = 100, memoryMi = 128 },
                    limits = new { cpuMillis = 500, memoryMi = 512 },
                },
                scaling = new
                {
                    minInstances = 0,
                    maxInstances = 5,
                    targetConcurrencyPerInstance = 4,
                    maxConcurrencyPerInstance = 8,
                    scaleDownDelaySeconds = 60,
                    activationTimeoutSeconds = 30,
                },
                handlers = new[]
                {
                    new
                    {
                        name = "webhook",
                        maxConcurrencyPerInstance = 1,
                        trigger = new
                            { type = "http", route = "orders", methods = new[] { "POST" }, exposure = "Internal" },
                    },
                },
            },
        });
}
