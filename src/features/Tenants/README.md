# Tenant membership and invitations

Tenants owns membership, invitation lifecycle, acceptance receipts and access-change hints.
Users owns verified identity persistence and default-tenant selection through its caller-session
Contracts. No tenant header is needed for discovery or invitation acceptance. Member management
uses the route tenant and ignores the active-tenant header.

Tenant Owners and Admins invite by email. Admins can grant Viewer, Member or Admin; only Owners
can grant or manage Owner invitations. These rules are the `pole/tenants.members.read` (Viewer),
`pole/tenants.members.manage` (Admin) and `pole/tenants.owners.manage` (Owner) permissions; live
membership fences in invitation and member transactions re-check them with `TenantsPermissions.Set`.
Invitation and member-management authority requires current tenant membership, including for a
platform administrator; the platform role adds nothing to a tenant role.

`GET /api/v1/tenants/{tenantId}/access` (`GetTenantAccess`, a self-service operation) returns the
caller's effective permissions in the route tenant: the tenant-wide role or null, the permissions
checked without a group, the ResourceGroup-scoped permissions for every group, and those that a role in
one group adds there. A non-member, platform administrators included, and
an unknown tenant both receive 403 `tenant.authorization.membership-required`. The console
authorizes every action from this response; see [multitenancy](../../../docs/multitenancy.md#effective-permissions).

A membership holds a tenant-wide role, roles in single resource groups, or both; see the
[model](../../../docs/multitenancy.md#model). `RemoveRolesOnResourceGroupDeletedConsumer` ends the roles
assigned in a deleted group. A member left without a role is removed through the same steps as a removed
member (default tenant, access hint, audit), recorded with the actor `pole/resource-group-deletion`. The
same transaction ends the group's roles in pending invitations and revokes those left without a role; an
invitation that keeps a role also keeps its link and revision. A repeated event changes nothing.

Member updates and invitations carry one complete `TenantRoleAssignment`; see
[assigning roles](../../../docs/multitenancy.md#assigning-roles). `AdmitResourceGroups` from
ResourceGroups Contracts confirms and fences the groups inside the transaction.

A platform administrator restores an Owner to a tenant with none reachable through
`POST /api/v1/platform/tenants/{tenantId}/owner-recovery` with an email and a mandatory reason.
Recovery is for someone else: the caller's own email, from the token claim or their stored member
email, returns 422 `tenants.owner-recovery.self-target` without any write, and an administrator who
needs access is invited by an Owner. A current member with the email is promoted to Owner; anyone
else receives an Owner invitation whose issuer kind is `PlatformRecovery`, so its delivery and
acceptance rely on that audited operation instead of a member's live role. An unexpired pending invitation for the email is replaced through
the same slot rotation as a resend, so its earlier link stops working; an expired, revoked or
accepted one leaves the slot free for a new invitation. A member who resends or updates a recovery
invitation becomes its issuer. Recovery never removes or demotes anyone, and both the platform and
the tenant audit log record it with the reason and any replacement. See [Owner recovery](../../../docs/multitenancy.md#owner-recovery).

`POST /api/v1/tenants/{tenantId}/invitations` creates a seven-day invitation. Each tenant and
normalized email has one durable slot, with at most one active invitation. A duplicate active
invitation returns 409. List invitations with GET on the same route; POST `/{id}/resend` rotates
the secret and expiry, POST `/{id}/revoke` invalidates it, and PUT `/{id}` replaces its roles and
sends a replacement link. Each management request includes positive `expectedRevision` from the
listed invitation `revision`; a stale revision returns safe `409 tenants.invitation.revision-conflict`
before mutation or outbox writes, including after resend or reuse of the tenant/email slot.
Only authorized managers can read this list. The Members screen shows
current members, pending/expired invitations, delivery state and last-owner protection.

There is no direct-add member endpoint or implementation. New and existing identities must use
invitations. An invitation alone never grants access. Opening `/invitations#token=...` previews
it; an explicit setup action starts account onboarding, and an explicit authenticated acceptance
is the only operation that grants membership. A new invitation fragment in the same open document replaces its capability immediately,
clears the fragment and fences all preview/onboarding/acceptance callbacks from the former link.
The frontend captures/removes the fragment before
initializing Keycloak; identity callbacks never contain that capability. A brief per-tab
sessionStorage handoff supports OIDC login, is cleared on initialization, and never stores bearer
tokens. Reopen the original invitation email after finishing the separate Keycloak actions email.

Acceptance requires the invited verified email and OIDC subject, live invitation state, and the
issuer's current authority for its current roles and active groups. Issuer removal or downgrade therefore invalidates
unacceptable grants. An existing member who accepts keeps their roles, except that an Owner-recovery
invitation makes them Owner in the same transaction. Identity collisions with existing Pole accounts return a safe `409` with
`tenants.invitation.identity-conflict`; a wrong or unverified recipient receives `403`.
A tenant-document write fences concurrent authority changes. Membership,
first Pole user, default selection, immutable acceptance receipt and membership outbox write
commit in one Mongo transaction. Concurrent first joins fence one subject's Users document, so
exactly one membership becomes default. Later acceptance opens that tenant without changing an
existing default. Removal preserves the identity and user; it repairs the default among remaining
memberships, or clears it after the last membership. The console then shows “You have no tenant yet”.
A fresh acceptance restores a valid default. Used-link retries cannot restore removed access.

Invitation secrets contain 256 random bits. Mongo stores only a hash for lookup and an envelope-
protected delivery value bound to tenant, invitation and revision. Outbox messages contain IDs
and revision only. The delivery consumer rechecks current revision, expiry and issuer authority,
then uses SMTP outside the transaction. Email reports the persisted UTC expiry, including
when delivery is delayed or a resend has rotated the expiry. Delivery state and its notification commit atomically.
SMTP is at-least-once: an in-flight email can arrive after a revoke/resend or be duplicated after
a process failure, but the obsolete link cannot grant access. Failed delivery is visible and
an authorized resend generates a new revision. Retain envelope keys needed by pending deliveries.

## Self-host mail and identity configuration

Configure Pole with a trusted frontend origin; request Host/Origin headers never build links:

```json
{
    "Invitations": {
        "FrontendUrl": "https://console.example.com",
        "Smtp": {
            "Host": "smtp.example.com",
            "Port": 587,
            "EnableSsl": true,
            "From": "pole@example.com",
            "Username": "pole"
        }
    },
    "KeycloakAdmin": {
        "BaseUrl": "https://identity.example.com",
        "Realm": "pole.control-plane",
        "AdminClientId": "pole.control-plane.admin",
        "FrontendClientId": "pole.control-plane.ui"
    }
}
```

The built-in sender validates `Invitations:Smtp` at host startup. Set a relay hostname or IP
address and a sender email address. The port must be 1–65535 and the send timeout must be
positive and at most five minutes (default 30 seconds). Omit both credentials for an anonymous
relay, or set both username and password. Connectivity and authentication are checked during delivery.

Provide `Invitations__Smtp__Password` and `KeycloakAdmin__AdminClientSecret` through your secret
store/environment. Configure SMTP separately on the Keycloak realm, with its own host, port,
sender, authentication and TLS settings. The development realm's `POLE_SMTP_HOST` and
`POLE_SMTP_PORT` placeholders are supplied by Aspire; production deployments must supply or
replace them with their real relay settings. Keycloak supports [environment placeholders during
realm import](https://www.keycloak.org/server/importExport). Keep public registration disabled
and allow the exact public frontend `/invitations` callback in the UI client's redirect URIs.
Configure Keycloak's public hostname and proxy settings so its emailed action links are reachable
by recipients. The admin client needs the existing manage-users service-account authority and,
on Keycloak 26.8.2 or later, the built-in `kc-admin-api` client scope as a default scope. Without
that scope's Admin REST API audience, Keycloak rejects the client's tokens and user management fails.

Aspire supplies the `pole-mail` Mailpit container to both Pole and Keycloak. Its `smtp` endpoint
receives mail; the `http` endpoint exposes the local inbox and JSON API. E2E instances use isolated
ports and container ownership. Mailpit is a development/test inbox, not a production relay.

Accepted member and invitation changes are recorded in the tenant audit log for administrators, in
the same transaction, with the changed tenant-wide and resource-group roles as the only values; tokens
are never recorded. See
[the audit README](../Audit/README.md#recording-a-mutation).

## Verification

`TenantInvitationTransactionTests` proves Mongo acceptance, retries, concurrent first joins,
identity checks, live issuer authority and rollback. `ResourceGroupRoleAssignmentTests` proves group
roles for members and invitations, including concurrent editors and group deletion. HTTP tests prove public capability boundaries,
route scoping and actual management authorization. `TenantAccessHttpTests` proves that every role
receives exactly the permissions the evaluator allows. Frontend tests cover permission restrictions,
origin changes and capability handoff. The real Aspire browser journeys exercise Keycloak,
both SMTP senders, new/existing invitees, revocation during setup and zero-membership re-entry.
