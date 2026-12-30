// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Events;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Events;
using Pole.Features.Telemetry.Runtime;
using Pole.Features.ComputeProfiles.Application.Bootstrap;
using Pole.Features.ContainerRegistries.Application;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Application.Bootstrap;
using Pole.Features.Functions.Application;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.GitOps.Application;
using Pole.Features.Outbox.Application;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Events;
using Pole.Features.PrivateAccess.Runtime;
using Pole.Features.Realtime.Application;
using Pole.Features.RedisServices.Application;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.RedisServices.Events;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Events;
using Pole.Features.ResourceDeployments.Application;
using Pole.Features.ResourceGroups.Application;
using Pole.Features.Secrets.Application;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.WebServices.Application;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Events;
using Pole.Observability;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Pole.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
Assembly[] serviceAssemblies =
[
    typeof(WebServiceEndpoints).Assembly, typeof(FunctionAppFeature).Assembly,
    typeof(FunctionRuntimeFeature).Assembly,
    typeof(BackupsFeature).Assembly,
    typeof(TelemetryFeature).Assembly,
    typeof(RedisServicesFeatureRegistration).Assembly,
    typeof(SeaweedFSFeatureRegistration).Assembly,
    typeof(ResourceConnectionsFeature).Assembly,
    typeof(PostgresFeatureRegistration).Assembly,
];
Assembly[] serviceEventAssemblies =
[
    typeof(WebServiceCreatedEvent).Assembly,
    typeof(FunctionAppCreatedEvent).Assembly,
    typeof(BackupConfigurationChangedEvent).Assembly,
    typeof(TelemetryDestinationChangedEvent).Assembly,
    typeof(RedisServiceCreatedEvent).Assembly,
    typeof(SeaweedFSServiceCreatedEvent).Assembly,
    typeof(ResourceConnectionCreatedEvent).Assembly,
    typeof(PostgresClusterCreatedEvent).Assembly,
];
Assembly[] assemblies = [.. PolePlatform.ApplicationAssemblies, .. serviceAssemblies];

builder.ConfigurePrivateAccessListener();
// UseHttpsRedirection runs outside Development; fail here rather than on every request.
if (!builder.Environment.IsDevelopment())
    PrivateAccessRuntime.RequireHttpsRedirectionPort(configuration);
builder.AddServiceDefaults();
builder.AddMongoDBClient("pole-database");
builder.AddFunctionOrleansHosting();
builder.AddSecurity();
builder.Services.AddTrustedProxies(configuration);

builder.Services
    .AddPolePlatform(
        configuration,
        serviceAssemblies,
        serviceEventAssemblies,
        [],
        development: builder.Environment.IsDevelopment())
    .AddEventBus(configuration, assemblies)
    .AddNetworkPolicyWait(configuration)
    .AddServiceFeatures(configuration)
    .AddFunctionRuntimeFeature(configuration)
    .AddPrivateAccessRuntime(configuration)
    .AddTelemetryRuntime(configuration)
    .AddServiceMigrations()
    .AddHangfireWithMongo(configuration)
    .AddOpenApi(options => options.AddSchemaTransformer<FSharpOptionSchemaTransformer>()
        .AddOperationTransformer<FSharpRequiredBodyTransformer>());
builder.Services.AddCors(options =>
{
    var frontendOrigin = configuration["Cors:FrontendOrigin"] ?? "http://localhost:5173";
    options.AddPolicy(
        "frontend-dev",
        policy => policy.WithOrigins(frontendOrigin)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders(TraceHeaders.CorrelationId, TraceHeaders.TraceId, HeaderNames.ETag));
});

// Build-time OpenAPI generation (scripts/openapi_snapshot.py) runs this entry point through app.Run() to
// read the endpoint graph. It needs the real service registrations, which shape parameter binding, but
// no infrastructure: hosted services such as the message bus and Orleans stay off.
var generatingOpenApiDocument = Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";
if (generatingOpenApiDocument)
    builder.Services.RemoveAll<IHostedService>();

var app = builder.Build();

if (!generatingOpenApiDocument)
{
    await app.Services.InitializePolePlatformAsync();
    app.Services.ValidateBackupProviders();
    app.Services.ValidateTelemetrySources();
    await app.Services.GetRequiredService<BootstrapDeploymentTargets>()();
    await app.Services.GetRequiredService<BootstrapComputeProfiles>()();
}

var functionGatewayOptions = app.Services.GetRequiredService<FunctionGatewayOptions>();
app.MapWhen(
    context => context.Connection.LocalPort == functionGatewayOptions.PublicPort ||
        context.Connection.LocalPort == functionGatewayOptions.InternalPort,
    functionApp =>
    {
        functionApp.UseTraceContext();
        functionApp.UseFunctionListenerIsolation();
        functionApp.Run(FunctionGatewayEndpointMapping.DispatchAsync);
    });

// After the Function gateway branch, which forwards X-Forwarded-* headers to functions itself.
app.UseTrustedProxies();
app.UsePrivateAccessRuntime();
if (configuration.GetValue<bool>($"{PrivateAccessBrokerOptions.Section}:Enabled"))
{
    app.MapPrivateAccessGatewayControlEndpoint();
    app.MapPrivateAccessGatewayStreamEndpoint();
    app.MapPrivateAccessStreamEndpoint();
}

app.MapDefaultEndpoints();
app.UseTraceContext();

if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();

app.UseRealtimeOriginGuard();
app.UseCors("frontend-dev");
app.UsePoleTenantPipeline();

if (!generatingOpenApiDocument)
{
    app.InitializeHangfireJobStorage();
    app.MapDevelopmentHangfireDashboard();
    app.Services
        .ScheduleBackupRecurringJobs()
        .ScheduleGitOpsRecurringJobs()
        .ScheduleOutboxRecurringJobs()
        .ScheduleSourceBuildRecurringJobs()
        .ScheduleResourceGroupRecurringJobs()
        .ScheduleResourceDeploymentRecurringJobs()
        .ScheduleResourceConnectionRecurringJobs()
        .ScheduleSecretProjectionRecurringJobs()
        .SchedulePostgresManagedDatabaseRecurringJobs()
        .ScheduleSeaweedFSRecurringJobs()
        .ScheduleRedisRecurringJobs()
        .ScheduleContainerRegistryRecurringJobs();
}

app.MapPoleCliDiscovery(configuration);

app.MapApiEndpoints();
app.Run();
