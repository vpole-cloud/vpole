// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Database;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Audit.Application;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.Secrets.Contracts;
using Pole.Features.WebServices.Application;
using Pole.Features.WebServices.Application.Auditing;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Mediator;
using Pole.Testing;
using Pole.Actors;

namespace Pole.Features.WebServices.Tests.Integration;

internal static class WebServicesTestHost
{
    internal static readonly WebServiceReferenceNames NoNames = new(
        new Dictionary<string, string>(),
        new Dictionary<string, string>());

    internal static ServiceProvider Create(WebServicesMongoFixture fixture, CreateWebServicePlatform platform)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<ITenantContextAccessor>(
            new TenantContextAccessor
            {
                Current = new TenantContext(
                    TestPlatformDefaults.TenantId,
                    "Test tenant",
                    TenantRole.Member,
                    ResourceGroupRoles.None),
            });
        services.AddScoped<IActorContext>(_ =>
        {
            var actors = new ActorContext();
            actors.Establish(new UserActor(TestPlatformDefaults.UserId, TestPlatformDefaults.UserEmail, false));
            return actors;
        });
        services.AddScoped<IMediator, Mediator.Mediator>();
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
        services.AddWebServicesAuthorization();
        services.AddScoped<IValidator<CreateWebServiceRequest>, CreateWebServiceRequestValidator>();
        services
            .AddScoped<IMediatorOutcomeHandler<CreateWebServiceRequest, CreateWebServiceOutcome>,
                CreateWebServiceHandler>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(fixture.Database);
        services.AddSingleton(fixture.StoreOutboxWrites);
        services.AddWebServicePersistence();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddSingleton(WebServiceAudit.Actions);
        services.AddScoped<LoadWebServiceReferenceNames>();
        // No service here uses a connection or a Secret.
        services.AddSingleton<LoadReadableConnectionNames>((
            _, _,
            _) => Task.FromResult(NoNames.Connections));
        services.AddSingleton<LoadSecretNames>((
            _, _,
            _) => Task.FromResult(NoNames.Secrets));
        services.AddSingleton<IGitOpsMutations, UnmanagedGitOps>();
        services.AddSingleton<IGitOwnership, UnmanagedGitOps>();
        services
            .AddScoped<IMediatorOutcomeHandler<RollbackWebServiceRequest, RollbackWebServiceOutcome>,
                RollbackWebServiceHandler>();
        services
            .AddScoped<IMediatorOutcomeHandler<GetWebServicesRequest, GetWebServicesOutcome>, GetWebServicesHandler>();
        services
            .AddScoped<IMediatorOutcomeHandler<GetWebServiceReleasesRequest, GetWebServiceReleasesOutcome>,
                GetWebServiceReleasesHandler>();
        platform.RegisterContracts(services, fixture.Client);
        ResourceGroupTestData.RegisterCreationContracts(services);
        return services.BuildServiceProvider(validateScopes: true);
    }
}
