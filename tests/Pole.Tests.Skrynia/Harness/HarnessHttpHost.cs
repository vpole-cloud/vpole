using System.Collections.Immutable;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Application;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Tenants.Domain;
using Pole.Observability;
using Pole.Platform.Hosting;

namespace Pole.SkryniaHarness;

public static class HarnessHttpHost
{
    public static async Task<WebApplication> StartAsync(HarnessHostOptions options)
    {
        Directory.CreateDirectory(options.SignalDirectory);
        var keyPath = Path.Combine(options.SignalDirectory, "synthetic-test-key.b64");
        await File.WriteAllTextAsync(
            keyPath,
            Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = "Production", ContentRootPath = options.SignalDirectory, Args = []
            });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(HarnessComposition.Configuration(keyPath));
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Services.AddHarness(options.DatabasePath, builder.Configuration);
        builder.Services.Configure<OutboxSettings>(settings => settings.ProcessingTriggerInterval = null);
        builder.Services
            .AddAuthentication(HarnessAuthentication.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HarnessAuthentication>(HarnessAuthentication.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services
            .AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.SignalDirectory, "data-protection")));
        WrapRealOutboxInsert(builder.Services, options);
        var app = builder.Build();
        try
        {
            await app.Services.InitializePolePlatformAsync();
            var database = app.Services.GetRequiredService<IMongoDatabase>();
            await SeedTenant(database, HarnessComposition.TenantId);
            await SeedTenant(database, HarnessComposition.OtherTenantId);
            app.UseTraceContext();
            app.UsePoleTenantPipeline();
            app.MapGroup("/api/v1").RequireTenantContext().RequireAuthorization().MapResourceGroupEndpoints();
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                .Single();
            var ledger = await database.GetCollection<BsonDocument>("__migrations")
                .Find(FilterDefinition<BsonDocument>.Empty)
                .ToListAsync();
            HarnessSignals.Write(
                Path.Combine(options.SignalDirectory, "ready.json"),
                new ReadySignal(Environment.ProcessId, address, ledger.Count, new BsonArray(ledger).ToJson()));
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task SeedTenant(IMongoDatabase database, string id)
    {
        var collection = database.GetCollection<Tenant>("Tenants");
        if (await collection.Find(tenant => tenant.Id == id).AnyAsync())
            return;
        var tenant = TenantFactory.Create("Skrynia test tenant", id);
        tenant = tenant with
        {
            Members = ImmutableList.Create(
                TenantFactory.CreateMember(id, HarnessComposition.UserId, HarnessComposition.Email, TenantRole.Owner))
        };
        await collection.InsertOneAsync(tenant);
    }

    private static void WrapRealOutboxInsert(IServiceCollection services, HarnessHostOptions options)
    {
        var original = services.Single(descriptor => descriptor.ServiceType == typeof(StoreOutboxWrites));
        var factory = original.ImplementationFactory ??
            throw new InvalidOperationException("Expected the production outbox factory registration.");
        services.Replace(
            ServiceDescriptor.Singleton<StoreOutboxWrites>(provider =>
            {
                var realInsert = (StoreOutboxWrites)factory(provider);
                var database = provider.GetRequiredService<IMongoDatabase>();
                return async (
                    session, writes,
                    ct) =>
                {
                    await realInsert(session, writes, ct);
                    if (writes.Count != 1)
                        throw new InvalidOperationException("Expected exactly one ResourceGroup outbox event.");
                    var created = writes.Select(write => write.Event).OfType<ResourceGroupCreatedEvent>().Single();
                    if (!session.IsInTransaction)
                        throw new InvalidOperationException("The outbox insert escaped the ResourceGroup transaction.");
                    var group = await database.GetCollection<ResourceGroup>("ResourceGroups")
                        .Find(session, group => group.Id == created.ResourceGroupId)
                        .SingleAsync(ct);
                    var scope = await database.GetCollection<IsolationScope>("IsolationScopes")
                        .Find(session, scope => scope.Id == group.DefaultIsolationScopeId)
                        .SingleAsync(ct);
                    var message = await database.GetCollection<OutboxMessage>("OutboxMessages")
                        .Find(
                            session,
                            message => message.TenantId == created.EventCore.TenantId &&
                                message.EventType == "pole.resource-groups/v1/resource-group-created")
                        .SortByDescending(message => message.EnqueuedAtUtc)
                        .FirstAsync(ct);
                    if (scope.ResourceGroupId != group.Id || scope.TenantId != group.TenantId ||
                        message.State is not PendingOutboxMessageState)
                        throw new InvalidOperationException(
                            "The staged records are not one linked pending ResourceGroup mutation.");
                    HarnessSignals.Write(
                        Path.Combine(options.SignalDirectory, "staged.json"),
                        new StagedSignal(
                            Environment.ProcessId,
                            group.Id,
                            scope.Id,
                            message.Id,
                            group.TenantId,
                            message.EventType));
                    if (options.PauseBeforeCommit)
                    {
                        // No test implementation of persistence: the real insert completed above.
                        // Never return to the production commit until the parent sends SIGKILL.
                        await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task
                            .WaitAsync(ct);
                    }
                };
            }));
    }
}
