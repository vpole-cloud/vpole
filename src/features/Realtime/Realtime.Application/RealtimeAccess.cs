// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Contracts;
using Pole.Features.Tenants.Contracts;

namespace Pole.Features.Realtime.Application;

/// <summary>The outcome of authorizing one subscription, or one change for one subscription.</summary>
public enum RealtimeAccessDecision
{
    Granted,

    /// <summary>
    ///     The caller lost the topic's scope: its tenant membership, the platform role or its own subject. Every
    ///     interest in that scope ends and the client is told the scope was revoked.
    /// </summary>
    ScopeDenied,

    /// <summary>
    ///     The membership remains, but this subscription is not authorized: the caller lacks the tenant topic's
    ///     permission, holds the group topic's permission in no group, or the subscribed resource is missing or
    ///     outside the caller's read scope. Only this subscription ends; missing and hidden resources are
    ///     indistinguishable.
    /// </summary>
    SubscriptionDenied,

    /// <summary>
    ///     The subscription stays authorized, but this change is not for this caller: one of its groups is not visible,
    ///     or it has no group and the caller's access does not cover every group. Nothing is sent or revoked.
    /// </summary>
    ChangeHidden,
}

/// <summary>
///     The multitenancy services that authorize resource-group topics: the same permission catalog, access resolver and
///     group locators as the HTTP pipeline, evaluated for a membership the caller loads at the moment of the decision.
/// </summary>
public sealed class RealtimeResourceGroupAccess(
    TenantPermissionEvaluatorFactory evaluators,
    ResourceGroupLocators locators,
    IServiceProvider services
)
{
    public ITenantPermissionEvaluator For(TenantContext context) => evaluators.For(context);

    /// <summary>The resource's group within <paramref name="scope" />, or null when it is missing or hidden.</summary>
    public Task<string?> LocateAsync(
        RealtimeTopic topic,
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken)
    {
        var registration = topic.ResourceType is { } type ? locators.Find(type) :
            topic.ResourceTypeName is { } name ? locators.FindNamed(name) : null;
        if (registration is null)
            throw new InvalidOperationException(
                $"Realtime topic '{topic.Name}' names a resource type without a registered resource-group locator.");
        return scope.IsEmpty
            ? Task.FromResult<string?>(null)
            : registration.Locate(services, scope, resourceId, cancellationToken);
    }
}

/// <summary>
///     Authorizes topic subscriptions and deliveries. Tenant and resource-group topics require current membership for
///     every caller. A tenant topic that names a read permission also requires it, and a resource-group topic requires
///     its read permission in the subscribed resource's group and in each delivered change's group. The platform
///     administrator role grants only platform topics.
/// </summary>
public sealed class RealtimeAccess(
    LoadTenantMember loadMember,
    RealtimeTopicRegistry registry,
    RealtimeResourceGroupAccess resourceGroups
)
{
    public RealtimeTopic? FindTopic(string name) => registry.Find(name);
    public bool IsAvailable(string name) => registry.Find(name) is not null && registry.IsEnabled(name);

    /// <summary>Authorizes a subscription against the caller's current access.</summary>
    public async Task<RealtimeAccessDecision> AuthorizeAsync(
        ClaimsPrincipal principal,
        RealtimeSubscriptionRequest request,
        CancellationToken cancellationToken) =>
        (await AuthorizeSubscriptionAsync(principal, request, cancellationToken)).Decision;

    /// <summary>
    ///     Authorizes delivering <paramref name="change" /> to one subscription: the subscription itself, then the
    ///     change's group and each of its additional groups, all of which must grant the permission. A change without a
    ///     group reaches only callers whose permission covers every group.
    /// </summary>
    public async Task<RealtimeAccessDecision> AuthorizeDeliveryAsync(
        ClaimsPrincipal principal,
        RealtimeSubscriptionRequest request,
        RealtimeChange change,
        CancellationToken cancellationToken)
    {
        var (decision, evaluator, topic) = await AuthorizeSubscriptionAsync(principal, request, cancellationToken);
        if (decision != RealtimeAccessDecision.Granted || topic?.Scope != RealtimeScope.ResourceGroup)
            return decision;
        var visible = change.ResourceGroupId is { } groupId
            ? evaluator!.Has(topic.ReadPermission!, groupId) &&
            (change.AdditionalResourceGroupIds ?? []).All(group => evaluator.Has(topic.ReadPermission!, group))
            : evaluator!.ReadScopeFor(topic.ReadPermission!).Groups is AllResourceGroups;
        return visible ? RealtimeAccessDecision.Granted : RealtimeAccessDecision.ChangeHidden;
    }

    private async Task<(RealtimeAccessDecision Decision, ITenantPermissionEvaluator? Evaluator, RealtimeTopic? Topic)>
        AuthorizeSubscriptionAsync(
            ClaimsPrincipal principal,
            RealtimeSubscriptionRequest request,
            CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            string.IsNullOrWhiteSpace(principal.FindFirstValue(Claims.UserId)))
            return (RealtimeAccessDecision.ScopeDenied, null, null);
        var topic = registry.Find(request.Topic);
        if (topic is null || request.ResourceId is { Length: > 200 })
            return (RealtimeAccessDecision.ScopeDenied, null, topic);
        if (topic.Scope == RealtimeScope.User)
            return (Decide(request.TenantId is null && request.ResourceId == principal.FindFirstValue(Claims.UserId)),
                null, topic);
        if (topic.Scope == RealtimeScope.Platform)
            return (Decide(principal.HasClaim(Claims.Roles, Roles.Admin) && request.TenantId is null), null, topic);
        if (!ObjectId.TryParse(request.TenantId, out var tenantId))
            return (RealtimeAccessDecision.ScopeDenied, null, topic);
        if (await loadMember(
                new LoadTenantMemberRequest(request.TenantId!, principal.FindFirstValue(Claims.UserId)!),
                cancellationToken: cancellationToken) is not TenantMemberSnapshot member)
            return (RealtimeAccessDecision.ScopeDenied, null, topic);
        if (topic.ReadPermission is null)
            return (RealtimeAccessDecision.Granted, null, topic);

        // Platform administration grants nothing here: the roles come from the live membership only.
        var evaluator = resourceGroups.For(Context(tenantId.ToString(), member));
        if (topic.Scope == RealtimeScope.Tenant)
            return (
                evaluator.Has(topic.ReadPermission)
                    ? RealtimeAccessDecision.Granted
                    : RealtimeAccessDecision.SubscriptionDenied, evaluator, topic);
        var scope = evaluator.ReadScopeFor(topic.ReadPermission);
        if (scope.IsEmpty)
            return (RealtimeAccessDecision.SubscriptionDenied, evaluator, topic);
        if (!topic.LocatesResources || request.ResourceId is null)
            return (RealtimeAccessDecision.Granted, evaluator, topic);
        // The client names only the resource; its group comes from the owner's locator within the read scope.
        var located = ObjectId.TryParse(request.ResourceId, out var resourceId)
            ? await resourceGroups.LocateAsync(topic, scope, resourceId.ToString(), cancellationToken)
            : null;
        return (located is null ? RealtimeAccessDecision.SubscriptionDenied : RealtimeAccessDecision.Granted, evaluator,
            topic);
    }

    private static RealtimeAccessDecision Decide(bool allowed) =>
        allowed ? RealtimeAccessDecision.Granted : RealtimeAccessDecision.ScopeDenied;

    private static TenantContext Context(string tenantId, TenantMemberSnapshot member) => new(
        tenantId,
        string.Empty,
        member.Role is { } role ? Role(role) : null,
        new ResourceGroupRoles(
            member.ResourceGroupRoles.Select(item => KeyValuePair.Create(item.Key, Role(item.Value)))));

    private static TenantRole Role(TenantMembershipRole role) => role switch
    {
        TenantMembershipRole.Viewer => TenantRole.Viewer,
        TenantMembershipRole.Member => TenantRole.Member,
        TenantMembershipRole.Admin => TenantRole.Admin,
        TenantMembershipRole.Owner => TenantRole.Owner,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown tenant role."),
    };
}
