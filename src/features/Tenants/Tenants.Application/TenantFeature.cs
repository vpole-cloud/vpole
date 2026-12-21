// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Contracts;
using Pole.Features.Tenants.Application.Identity;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Application.Tenants;
using Pole.Features.Tenants.Contracts;
using Pole.Features.Tenants.Domain;
using Pole.Mediator;
using Pole.ResultType;

namespace Pole.Features.Tenants.Application;

public static class TenantFeature
{
    public static IServiceCollection AddTenantsFeature(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<Tenant>("Tenants"));
        services.AddTenantPermissions(TenantsPermissions.Set);
        services.AddSingleton(TenantAccessAudit.MemberActions);
        services.AddSingleton(TenantAccessAudit.InvitationActions);
        services.AddSingleton(TenantAudit.TenantActions);
        services.AddSingleton(TenantAudit.PlatformActions);
        services.TryAddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TenantInvitation>("TenantInvitations"));
        services.TryAddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TenantInvitationAcceptance>("TenantInvitationAcceptances"));
        services.TryAddScoped<IssueTenantInvitation>();
        services.TryAddScoped<RotateTenantInvitation>();
        services.TryAddScoped<MongoPersistTenantInvitation>();
        services.TryAddScoped<PersistTenantInvitation>(provider => provider
            .GetRequiredService<MongoPersistTenantInvitation>()
            .InvokeAsync);
        services.TryAddScoped<MongoAcceptTenantInvitation>();
        services.TryAddScoped<PersistAcceptedTenantInvitation>(provider => provider
            .GetRequiredService<MongoAcceptTenantInvitation>()
            .InvokeAsync);
        services.AddOptions<InvitationOptions>().BindConfiguration("Invitations");
        services.TryAddSingleton<InvitationLinks>();
        services.TryAddScoped<MongoLoadInvitation>();
        services.TryAddScoped<ManageInvitation>();
        services.AddSingleton(RealtimeTopic.TenantScoped("tenant-members", TenantsPermissions.MembersRead));
        services.TryAddScoped<StartInvitationOnboarding>();
        AddDefaultInvitationMail(services);
        services.TryAddScoped<DeliverTenantInvitation>();
        services.AddHttpContextAccessor();
        services.AddSingleton(new RealtimeTopic("tenant-access", RealtimeScope.User));
        services.AddOutcomeTransaction<PersistRemovedTenantMemberOutcome>();
        services.AddOutcomeTransaction<PersistUpdatedTenantMemberRolesOutcome>();
        services.AddOutcomeTransaction<Unit>();
        services.TryAddScoped<ITenantContextAccessor, TenantContextAccessor>();
        services.AddHttpProblemMappings(TenantMemberAuthorizationHttpProblemMappings.All);

        services.TryAddScoped<MongoLoadTenant>();
        services.TryAddScoped<LoadTenant>(provider => provider.GetRequiredService<MongoLoadTenant>().InvokeAsync);
        services.TryAddScoped<MongoLoadTenantsForUser>();
        services.TryAddScoped<LoadTenantsForUser>(provider => provider
            .GetRequiredService<MongoLoadTenantsForUser>()
            .InvokeAsync);
        services.TryAddScoped<MongoPersistCreatedTenant>();
        services.TryAddScoped<PersistCreatedTenant>(provider => provider
            .GetRequiredService<MongoPersistCreatedTenant>()
            .InvokeAsync);
        services.TryAddScoped<MongoPersistUpdatedTenantMemberRoles>();
        services.TryAddScoped<PersistUpdatedTenantMemberRoles>(provider => provider
            .GetRequiredService<MongoPersistUpdatedTenantMemberRoles>()
            .InvokeAsync);
        services.TryAddScoped<MongoPersistTenantOwnerRecovery>();
        services.TryAddScoped<PersistTenantOwnerRecovery>(provider => provider
            .GetRequiredService<MongoPersistTenantOwnerRecovery>()
            .InvokeAsync);
        services.TryAddScoped<CompleteTenantMembershipRemoval>();
        services.TryAddScoped<MongoRemoveInvitedResourceGroupRoles>();
        services.TryAddScoped<RemoveInvitedResourceGroupRoles>(provider => provider
            .GetRequiredService<MongoRemoveInvitedResourceGroupRoles>()
            .InvokeAsync);
        services.TryAddScoped<MongoRemoveResourceGroupRoles>();
        services.TryAddScoped<RemoveResourceGroupRoles>(provider => provider
            .GetRequiredService<MongoRemoveResourceGroupRoles>()
            .InvokeAsync);
        services.TryAddScoped<MongoPersistRemovedTenantMember>();
        services.TryAddScoped<PersistRemovedTenantMember>(provider => provider
            .GetRequiredService<MongoPersistRemovedTenantMember>()
            .InvokeAsync);
        services.TryAddScoped<MongoEnsureDefaultTenant>();
        services.TryAddScoped<EnsureDefaultTenant>(provider => provider
            .GetRequiredService<MongoEnsureDefaultTenant>()
            .InvokeAsync);
        services.TryAddScoped<MongoLoadTenantIdentity>();
        services.TryAddScoped<LoadTenantIdentity>(provider => provider
            .GetRequiredService<MongoLoadTenantIdentity>()
            .InvokeAsync);
        services.TryAddScoped<MongoFenceTenantIdentity>();
        services.TryAddScoped<FenceTenantIdentity>(provider => provider
            .GetRequiredService<MongoFenceTenantIdentity>()
            .InvokeAsync);
        services.TryAddScoped<MongoLoadTenantMember>();
        services.TryAddScoped<LoadTenantMember>(provider => provider
            .GetRequiredService<MongoLoadTenantMember>()
            .InvokeAsync);
        services.TryAddScoped<MongoEnsureTenantsExist>();
        services.TryAddScoped<EnsureTenantsExist>(provider => provider
            .GetRequiredService<MongoEnsureTenantsExist>()
            .InvokeAsync);

        return services;
    }

    private static void AddDefaultInvitationMail(IServiceCollection services)
    {
        if (services.Any(service => service.ServiceType == typeof(SendInvitationMail) && !service.IsKeyedService))
            return;

        services.AddSingleton<IValidateOptions<InvitationSmtpOptions>, InvitationSmtpOptionsValidator>();
        services.AddOptions<InvitationSmtpOptions>()
            .BindConfiguration(InvitationSmtpOptions.SectionName)
            .ValidateOnStart();
        services.TryAddScoped<SmtpInvitationMail>();
        services.AddScoped<SendInvitationMail>(provider => provider.GetRequiredService<SmtpInvitationMail>().SendAsync);
    }

    private static void AddOutcomeTransaction<TOutcome>(this IServiceCollection services)
        where TOutcome : notnull => services.TryAddScoped<RunMongoOutcomeTransaction<TOutcome>>(provider =>
        provider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);

    /// <summary>
    ///     Adds the tenant-member authorization stage after the common mediator stages.
    ///     The composition root invokes this separately so its position in the pipeline
    ///     remains validation, tenant authorization, then tenant-member authorization.
    /// </summary>
    public static IServiceCollection AddTenantMemberAuthorizationBehavior(this IServiceCollection services)
    {
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantMemberAuthorizationBehavior<,>));
        return services;
    }
}
