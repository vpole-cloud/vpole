// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class TenantAuthorizationBehaviorTests
{
    private const string ReadPermission = "test/things.read";
    private const string WritePermission = "test/things.write";
    private const string GroupPermission = "test/things.group-write";
    private const string SecretPermission = "test/things.secret.read";

    // Tenant-scoped: these undeclared operations test the tenant-level check. Resource-group targets are
    // covered by ResourceGroupAuthorizationBehaviorTests.
    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "test/things",
            [
                new TenantPermission(ReadPermission, TenantPermissionScope.Tenant, TenantRole.Viewer),
                new TenantPermission(WritePermission, TenantPermissionScope.Tenant, TenantRole.Member),
                new TenantPermission(SecretPermission, TenantPermissionScope.Tenant, TenantRole.Admin),
                new TenantPermission(GroupPermission, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            ]),
    ]);

    [Fact]
    public async Task MissingTenantSelectionIsARequestValidationRejection()
    {
        var behavior = CreateBehavior<WriteRequest>(tenantContext: null);

        var result = await behavior.Handle(new WriteRequest(null), MustNotRun, CancellationToken.None);

        var rejected = Assert.IsType<RequestValidationRejected>(AssertRejected(result));
        Assert.Contains(TenantHeaders.TenantId, rejected.Errors.Keys);
    }

    [Fact]
    public async Task TenantOperationRequiresResolvedContext()
    {
        var behavior = CreateBehavior<WriteRequest>(tenantContext: null);

        var result = await behavior.Handle(new WriteRequest("tenant-1"), MustNotRun, CancellationToken.None);

        Assert.IsType<TenantContextRequired>(AssertRejected(result));
    }

    [Theory]
    [InlineData(TenantRole.Viewer, true, false, false)]
    [InlineData(TenantRole.Member, true, true, false)]
    [InlineData(TenantRole.Admin, true, true, true)]
    [InlineData(TenantRole.Owner, true, true, true)]
    public async Task RolesReceiveTheirDeclaredPermissions(TenantRole role, bool read, bool write, bool secret)
    {
        await AssertAllowed(new ReadRequest("tenant-1"), role, read, ReadPermission);
        await AssertAllowed(new WriteRequest("tenant-1"), role, write, WritePermission);
        await AssertAllowed(new SecretRequest("tenant-1"), role, secret, SecretPermission);
    }

    [Fact]
    public async Task APermissionMissingFromTheCatalogIsGrantedToNoRole()
    {
        var behavior = CreateBehavior<UnknownPermissionRequest>(Context(TenantRole.Owner));

        var result = await behavior.Handle(
            new UnknownPermissionRequest("tenant-1"),
            MustNotRun,
            CancellationToken.None);

        Assert.Equal("test/things.unknown", Assert.IsType<TenantPermissionRequired>(AssertRejected(result)).Permission);
    }

    [Fact]
    public async Task ATenantOperationWithoutAPermissionIsRejected()
    {
        var behavior = CreateBehavior<UndeclaredTenantRequest>(Context(TenantRole.Owner));

        var result = await behavior.Handle(
            new UndeclaredTenantRequest("tenant-1"),
            MustNotRun,
            CancellationToken.None);

        Assert.IsType<OperationAccessUndeclared>(AssertRejected(result));
    }

    [Fact]
    public async Task AnUnclassifiedOperationIsRejected()
    {
        var behavior = CreateBehavior<UnclassifiedRequest>(Context(TenantRole.Owner), AdminClaim);

        var result = await behavior.Handle(new UnclassifiedRequest(), MustNotRun, CancellationToken.None);

        Assert.Equal(
            nameof(UnclassifiedRequest),
            Assert.IsType<OperationAccessUndeclared>(AssertRejected(result)).Operation);
    }

    [Fact]
    public async Task AnOperationWithSeveralClassificationsIsRejected()
    {
        var behavior = CreateBehavior<AmbiguousRequest>(Context(TenantRole.Owner), AdminClaim);

        var result = await behavior.Handle(new AmbiguousRequest("tenant-1"), MustNotRun, CancellationToken.None);

        Assert.IsType<OperationAccessUndeclared>(AssertRejected(result));
    }

    [Fact]
    public async Task PlatformAdministratorReceivesNoTenantPermissions()
    {
        var withoutTenant = CreateBehavior<ReadRequest>(tenantContext: null, AdminClaim);
        Assert.IsType<TenantContextRequired>(
            AssertRejected(await withoutTenant.Handle(new ReadRequest("tenant-1"), MustNotRun, CancellationToken.None)));

        var asViewer = CreateBehavior<WriteRequest>(Context(TenantRole.Viewer), AdminClaim);
        Assert.IsType<TenantPermissionRequired>(
            AssertRejected(await asViewer.Handle(new WriteRequest("tenant-1"), MustNotRun, CancellationToken.None)));
    }

    [Fact]
    public async Task ARequestCannotUseAnotherTenant()
    {
        var behavior = CreateBehavior<WriteRequest>(Context(TenantRole.Owner), AdminClaim);

        var result = await behavior.Handle(new WriteRequest("tenant-2"), MustNotRun, CancellationToken.None);

        Assert.IsType<TenantContextMismatch>(AssertRejected(result));
    }

    [Fact]
    public async Task PlatformOperationRequiresAdminWithoutTenantContext()
    {
        var request = new PlatformRequest("target-tenant");
        var unauthorized = CreateBehavior<PlatformRequest>(tenantContext: null);
        Assert.IsType<TenantPlatformAdminRequired>(
            AssertRejected(await unauthorized.Handle(request, MustNotRun, CancellationToken.None)));

        var authorized = CreateBehavior<PlatformRequest>(null, AdminClaim);
        var allowed = await authorized.Handle(request, Handled, CancellationToken.None);
        Assert.Equal("handled", allowed.Match(value => value, _ => "rejected"));
    }

    [Fact]
    public async Task UnauthenticatedAdminClaimCannotAuthorizeAPlatformOperation()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([AdminClaim])),
        };
        var behavior = TenantAuthorizationPipeline.Create<PlatformRequest>(
            Catalog,
            new TenantContextAccessor(),
            new HttpContextAccessor { HttpContext = context });

        var result = await behavior.Handle(new PlatformRequest("tenant-1"), MustNotRun, CancellationToken.None);

        Assert.IsType<TenantPlatformAdminRequired>(AssertRejected(result));
    }

    [Fact]
    public async Task AnAnonymousActorCannotUseAResolvedTenant()
    {
        var result = await CreateBehaviorFor<ReadRequest>(new AnonymousActor(), Context(TenantRole.Owner))
            .Handle(new ReadRequest("tenant-1"), MustNotRun, CancellationToken.None);

        Assert.IsType<UserActorRequired>(AssertRejected(result));
    }

    [Fact]
    public async Task AnActorOtherThanAUserIsRefusedForEveryClassification()
    {
        var worker = new WorkerActor();

        Assert.IsType<UserActorRequired>(
            AssertRejected(
                await CreateBehaviorFor<ReadRequest>(worker, Context(TenantRole.Owner))
                    .Handle(new ReadRequest("tenant-1"), MustNotRun, CancellationToken.None)));
        Assert.IsType<UserActorRequired>(
            AssertRejected(
                await CreateBehaviorFor<PlatformRequest>(worker, null)
                    .Handle(new PlatformRequest("tenant-1"), MustNotRun, CancellationToken.None)));
        Assert.IsType<UserActorRequired>(
            AssertRejected(
                await CreateBehaviorFor<SelfServiceRequest>(worker, null)
                    .Handle(new SelfServiceRequest(), MustNotRun, CancellationToken.None)));
        Assert.IsType<UserActorRequired>(
            AssertRejected(
                await CreateBehaviorFor<PublicRequest>(worker, null)
                    .Handle(new PublicRequest(), MustNotRun, CancellationToken.None)));
    }

    [Fact]
    public async Task AnAutomationActorSendsOnlyTheResourceCommandItCovers()
    {
        // It has no tenant context, so nothing here depends on a membership or role.
        var command = new WidgetCommand("tenant-1", "first", ResourceCommandEffect.Apply);
        var automation = new WidgetAutomation(
            new ResourceCommandTarget("tenant-1", "Widget", "first", ResourceCommandEffect.Apply));

        var covered = await CreateBehaviorFor<WidgetCommand>(automation, null)
            .Handle(command, Handled, CancellationToken.None);

        Assert.Equal("handled", covered.Match(value => value, _ => "rejected"));
        foreach (var other in new[]
                 {
                     command with { TenantId = "tenant-2" }, command with { TenantId = null },
                     command with { ResourceName = "second" },
                     command with { Effect = ResourceCommandEffect.Remove },
                 })
            Assert.IsType<AutomationCommandNotCovered>(
                AssertRejected(
                    await CreateBehaviorFor<WidgetCommand>(automation, null)
                        .Handle(other, MustNotRun, CancellationToken.None)));
    }

    [Fact]
    public async Task AnAutomationActorCannotSendAnyOtherOperation()
    {
        var automation = new WidgetAutomation(
            new ResourceCommandTarget("tenant-1", "Widget", "first", ResourceCommandEffect.Apply));

        await AssertUserRequired(new ReadRequest("tenant-1"), Context(TenantRole.Owner));
        await AssertUserRequired(new PlatformRequest("tenant-1"), null);
        await AssertUserRequired(new SelfServiceRequest(), null);
        await AssertUserRequired(new PublicRequest(), null);
        await AssertUserRequired(new MemberRequest("tenant-1"), null);
        await AssertUserRequired(new CredentialRequest(), null);

        async Task AssertUserRequired<TRequest>(TRequest request, TenantContext? tenant)
            where TRequest : IMediatorRequest<string> => Assert.IsType<UserActorRequired>(
            AssertRejected(
                await CreateBehaviorFor<TRequest>(automation, tenant)
                    .Handle(request, MustNotRun, CancellationToken.None)));
    }

    [Fact]
    public async Task TheResourceCommandMarkerAloneDoesNotAuthorizeAUser()
    {
        var result = await CreateBehaviorFor<WidgetCommand>(
                new UserActor("user-1", null, false),
                Context(TenantRole.Owner))
            .Handle(
                new WidgetCommand("tenant-1", "first", ResourceCommandEffect.Apply),
                MustNotRun,
                CancellationToken.None);

        Assert.IsType<OperationAccessUndeclared>(AssertRejected(result));
    }

    [Fact]
    public async Task AnAnonymousActorCanRunAPublicOperation()
    {
        var result = await CreateBehaviorFor<PublicRequest>(new AnonymousActor(), null)
            .Handle(new PublicRequest(), Handled, CancellationToken.None);

        Assert.Equal("handled", result.Match(value => value, _ => "rejected"));
    }

    [Fact]
    public async Task AScopeWithoutAnEstablishedActorFailsInsteadOfBeingAuthorized()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateBehaviorFor<PublicRequest>(null, null)
            .Handle(new PublicRequest(), MustNotRun, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateBehaviorFor<ReadRequest>(null, Context(TenantRole.Owner))
                .Handle(new ReadRequest("tenant-1"), MustNotRun, CancellationToken.None));
    }

    private static readonly Claim AdminClaim = new(Claims.Roles, Roles.Admin);

    private static TenantContext Context(TenantRole role) => new("tenant-1", "Tenant 1", role, ResourceGroupRoles.None);

    private static async Task AssertAllowed<TRequest>(
        TRequest request,
        TenantRole role,
        bool allowed,
        string permission)
        where TRequest : IMediatorRequest<string>
    {
        var result = await CreateBehavior<TRequest>(Context(role)).Handle(request, Handled, CancellationToken.None);
        if (allowed)
            Assert.Equal("handled", result.Match(value => value, rejected => rejected.Reason.ToString()!));
        else
            Assert.Equal(permission, Assert.IsType<TenantPermissionRequired>(AssertRejected(result)).Permission);
    }

    private static Task<MediatorResult<string>> Handled() => Task.FromResult<MediatorResult<string>>("handled");

    private static Task<MediatorResult<string>> MustNotRun() => throw new XunitException("Handler must not execute.");

    private static TenantAuthorizationBehavior<TRequest, string> CreateBehavior<TRequest>(
        TenantContext? tenantContext,
        params Claim[] claims)
        where TRequest : IMediatorRequest<string>
    {
        var tenantContextAccessor = new TenantContextAccessor
        {
            Current = tenantContext,
        };
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            },
        };

        return TenantAuthorizationPipeline.Create<TRequest>(Catalog, tenantContextAccessor, httpContextAccessor);
    }

    private static TenantAuthorizationBehavior<TRequest, string> CreateBehaviorFor<TRequest>(
        Actor? actor,
        TenantContext? tenantContext)
        where TRequest : IMediatorRequest<string>
    {
        var tenants = new TenantContextAccessor { Current = tenantContext };
        var actors = new ActorContext();
        if (actor is not null)
            actors.Establish(actor);
        var permissions = new TenantPermissionEvaluator(
            tenants,
            Catalog,
            new MembershipResourceGroupAccessResolver());
        return new TenantAuthorizationBehavior<TRequest, string>(
            tenants,
            permissions,
            Catalog,
            new ResourceGroupAuthorizer(
                permissions,
                Catalog,
                new ResourceGroupLocators([]),
                new AuthorizedNames(),
                new ServiceCollection().BuildServiceProvider()),
            actors);
    }

    private static IMediatorRejection AssertRejected(MediatorResult<string> result) => result switch
    {
        string value => throw new XunitException($"Expected a pipeline rejection, but received '{value}'."),
        PipelineRejected rejected => rejected.Reason,
    };

    private sealed record PlatformRequest(
        string TenantId
    ) : IMediatorRequest<string>, IPlatformTenantOperation;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record ReadRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(WritePermission)]
    private sealed record WriteRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(SecretPermission)]
    private sealed record SecretRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission("test/things.unknown")]
    private sealed record UnknownPermissionRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    private sealed record UndeclaredTenantRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record AmbiguousRequest(
        string? TenantId
    ) : IMediatorRequest<string>, ITenantOperation, IPlatformOperation;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record WidgetCommand(
        string? TenantId,
        string ResourceName,
        ResourceCommandEffect Effect
    ) : IMediatorRequest<string>, ITenantResourceCommand
    {
        public string ResourceKind => "Widget";
    }

    private sealed record WidgetAutomation(
        ResourceCommandTarget Target
    ) : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => target == Target;
    }

    private sealed record WorkerActor : Actor;

    private sealed record SelfServiceRequest : IMediatorRequest<string>, ISelfServiceOperation;

    private sealed record PublicRequest : IMediatorRequest<string>, IPublicOperation;

    private sealed record MemberRequest(
        string TenantId
    ) : IMediatorRequest<string>, ITenantMemberOperation;

    private sealed record CredentialRequest : IMediatorRequest<string>, ICredentialOperation;

    private sealed record UnclassifiedRequest : IMediatorRequest<string>;
}
