# Realtime hosting across API replicas

Realtime is opt-in through `Realtime:Enabled`. Disabling it leaves polling available and does
not register Redis connections, cookie tickets or the SignalR Redis backplane. Topic owners
register their own scope, read authorization and lifecycle adapters; enabling the transport
alone does not acknowledge coverage for an unregistered or disabled topic.

## Shared infrastructure

All replicas in one Pole installation must use the same dedicated `ConnectionStrings:realtime`,
Data Protection application name (`Pole`), persistent Redis keyring and private key-protection
certificate. This infrastructure Redis is separate from RedisServices workloads. Redis provides
both the SignalR backplane and the expiring session/subscription registry.

Configure Redis persistence and `maxmemory-policy noeviction`. The Data Protection keyring has no
TTL and must survive Redis/container restarts. Tickets, subscriptions and their indices expire;
losing them disconnects current coverage until the browser bootstraps a fresh session and resyncs
its HTTP queries. Backplane notifications are transient and are not replayed after an outage.
Run Redis near the API replicas and restrict access to the API identity. Use an authenticated TLS
connection string when Redis crosses an untrusted network.

The composition root calls `AddRealtimeFeature(configuration, development)` followed by
`AddRealtimeRedis(configuration, development)`, installs `UseRealtimeOriginGuard()` before
realtime endpoints, and calls `MapRealtimeEndpoints()`. Both registration methods return early
when disabled. The Redis adapter belongs to Realtime.Application; the host supplies configuration.

## Cookie and authorization boundary

The browser POSTs its bearer-authenticated bootstrap to `/api/v1/realtime/session`; subsequent
hub negotiation/transports use the host-only HttpOnly cookie. Production uses Secure and Lax,
requires a same-site reverse proxy and never puts JWT/refresh tokens in URLs. The bootstrap copies
only issuer, subject, IdP session, roles and an opaque realtime session ID. The distributed ticket
key is that ID; its value is a Data Protection protected framework ticket with no saved tokens.
Expiry is the earlier of bearer expiry and five minutes, and renewal is explicit rather than
sliding. A renewal cannot recreate a ticket removed by logout. The browser renews 10 seconds before
the ticket expires. When the access token limits the ticket, an early renewal would gain nothing, so
the browser keeps the connection until the token expires and reconnects with the next token.

The connection authenticates an account rather than a selected tenant. Each subscription is
validated against its provider's registered scope and current read permission. Publisher delivery
loads the current ticket and rechecks permission. Tenant-topic indices use distinct keys for each
tenant. Atomic Lua updates maintain connection/topic/session indices together; logout removes all
session interests and fences concurrent late subscriptions for the maximum session lifetime.

## Resource-group scope

Topics are classified as Platform, User, Tenant or ResourceGroup. A Tenant topic may name a Tenant-scoped
read permission, such as domains; without one it serves every member. A ResourceGroup topic names its
group-scoped read permission and, for per-resource subscriptions, a resource type whose locator is
registered; `RealtimeTopicStartupValidation` fails startup otherwise. Subscribe and Heartbeat
evaluate the caller's live membership with the HTTP permission catalog and resource-group resolver:

- A subscription to a Tenant topic whose permission the caller lacks is acknowledged `covered:false`, and one
  that loses it ends with `SubscriptionRevoked`.
- A per-resource subscription whose resource is hidden or missing is acknowledged `covered:false`
  and registers no interest. Both cases look the same to the client.
- A topic-wide subscription needs at least one group that grants the permission.
- A change with a group is delivered only when the recipient holds the permission in that group and
  in each of its `AdditionalResourceGroupIds`, which a resource of several groups names (a
  connection change carries its source's group and its destination's). A hidden change is skipped
  without revoking the subscription. A change without a group is delivered only to recipients who
  read every group. The publisher rejects additional groups on a change without a primary group or
  outside a ResourceGroup topic, and additional groups never leave the server.
- When a resource becomes hidden during a connection, delivery or the next heartbeat removes only
  that subscription and sends `SubscriptionRevoked(subscription)`. If that happens while a delivery
  is being dispatched, sibling subscriptions of the connection that are still granted keep the send.
  Losing the membership or the session still removes every tenant subscription and sends
  `AccessRevoked(tenantId)`.

Every check runs in the publishing replica against shared Redis subscriptions and current access,
so a revocation takes effect on the next delivery from any replica without reconnecting. Delivery
authorizes each recipient twice, before and again while dispatching, so a per-resource subscription
costs two locator reads (one indexed query each) per delivered change.

`Realtime:AllowedOrigins` must contain exact HTTP(S) origins, with no path, trailing slash, query
or wildcard. Credentialed CORS and the origin guard protect cookie changes, negotiation and
WebSocket upgrades. A safe transport GET without Origin is accepted only with
`Sec-Fetch-Site: same-origin`; WebSocket upgrades and mutating requests always require an exact
allowed Origin. Proxies must forward Origin and upgrade headers correctly. Redis scale-out still
requires affinity for negotiated connection transports unless clients use WebSockets with skipped
negotiation; the browser may use fallback transports, so configure replica affinity at the proxy.

The proxy must keep a quiet WebSocket open for longer than 30 seconds. Both sides send a ping every
15 seconds and give up after 30 seconds without one. Set the idle timeout of upgraded connections
above that: `proxy_read_timeout` for nginx, `timeout tunnel` for HAProxy, and the idle timeout of a
cloud load balancer. Traefik keeps upgraded connections open with its default settings. A shorter
timeout shows up as `pole.realtime.reconnects`; see [the metrics](observability.md#realtime-and-native-observation-metrics).

See Microsoft's [Redis backplane guidance](https://learn.microsoft.com/en-us/aspnet/core/signalr/redis-backplane).

## Production configuration

Provide `Realtime:KeyProtectionCertificatePath` to a PFX containing its private key and supply
`Realtime:KeyProtectionCertificatePassword` from the deployment's secret configuration when the
PFX is password protected. All replicas must read the same certificate. The adapter fails startup
when realtime is enabled without its Redis connection or encryption certificate. Redis XML key
material is encrypted with the certificate; the certificate and its password must be backed up
separately from Redis. Do not remove the old certificate while persisted keys still need it; rotate
with a controlled keyring/certificate migration. Microsoft documents the
[Data Protection key storage and encryption contract](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/implementation/key-storage-providers).

A shared Redis endpoint is an installation boundary: independent Pole installations must use
separate Redis databases or endpoints, because registry keys and backplane channels use stable
Pole names. Do not share a database across unrelated installations.

## Local Aspire

Set `Realtime:Enabled=true` in AppHost configuration or `Realtime__Enabled=true` in its environment.
The default AppHost configuration leaves it disabled. When enabled, Aspire creates a dedicated
`realtime` Redis resource, enables AOF persistence and no eviction, supplies its connection string
to the API and waits for Redis. Its allowed frontend Origin comes from the actual Vite endpoint,
including the dynamically assigned E2E port. E2E Redis keeps persistence within its session
container and uses no shared named volume, so isolated runs do not reuse another run's keyring.

For local runs without an explicit certificate path, Aspire generates
`.artifacts/realtime/key-protection.pfx`, restricts its file permissions to the current user on
Unix, and reuses it across restarts. This ignored local certificate is for development only. If
using a password-protected certificate through Aspire, set its path and the secret parameter
`Parameters:realtime-key-protection-certificate-password`; Aspire passes the password as a secret
parameter. Publish mode requires an explicit certificate path.

## Failure and validation

Redis commands use fail-fast backlog behavior. Redis unavailability prevents ticket reads and
new subscription coverage instead of accepting an unverified local session. The browser restores
polling when its realtime connection is unhealthy, and after reconnect it waits for subscription
acknowledgement then refetches active HTTP queries. Outages can lose transient invalidations, so
HTTP/polling safety reads remain necessary. External IdP logout has no backchannel in this stage;
an established session expires within five minutes, and explicit Pole logout revokes it immediately.
An already issued valid bearer can bootstrap another session until that bearer expires. A hard
five-minute bound on external IdP logout therefore requires token introspection or a backchannel;
cookie expiry alone does not provide it.

`RealtimeRedisTests` uses a disposable persistent Redis plus two actual Kestrel servers and
SignalR WebSocket clients. It proves shared encrypted tickets and keyrings, tenant index isolation,
atomic replacement/removal, revocation fencing, cross-replica delivery, API restart, Redis outage
failure and recovery. `RedisInfrastructureRegistrationTests` proves disabled composition and
required connection/certificate configuration. These focused checks require a Docker-compatible
runtime; broader Aspire/browser/Keycloak rollout verification remains in the final realtime gate.

## Coverage, observation and rollback

Apply the same realtime/topic settings on every API replica. An empty `Realtime:EnabledTopics`
list enables all registered topics; a nonempty list is an allowlist, not a blocklist. Removing a
topic from that allowlist returns only its consumers to existing fallback behavior. Unknown enabled
topic names fail startup while realtime is enabled. Set `Realtime:Enabled=false` for transport
rollback: no Redis connections/ticket adapters/backplane are required, and HTTP remains usable.
Do not delete a shared keyring or certificate as a rollback action.

`ResourceDeployments:Observation:Enabled=false` returns runtime observation topics to uncovered
HTTP reads. `StorageProfiles:Observation:Enabled=false` independently stops platform storage
observation ownership. The latter option is owned by StorageProfiles; its limits include
`MaximumSources` (16), `ScanBatchSize` (64), `MaximumItemsPerKind` (2000) and
`MaximumSnapshotBytes` (4 MiB). Disabled transport also disables both observation owners.
Roll out changes consistently and expect current clients to resubscribe/resync; notifications are
transient, so rollback/restart recovery depends on authoritative HTTP, not replay.

Covered metadata uses 60-second safety reads. Runtime health/diagnostics use 30-second covered
validation and 20-second uncovered reads; storage uses 30-second covered validation and retains
initial/manual/visibility discovery when uncovered. Stable WebService detail keeps its prior
initial/manual behavior when uncovered; known reconciliation keeps its 2.5-second polling.
Runtime health and storage evidence expire
at 45 seconds. Hidden pages release interests. Native owners use 30-second Mongo leases renewed
every 10 seconds, exact target credential versions and five-minute inactive payload retention.
Read epochs, retained observation floors and final transaction deadline checks fence late responses,
source loss, expired demand/leases and old owner commits. A source hint alone never grants coverage.

Monitor bounded realtime delivery/coverage counters, observation source/sample outcomes,
LIST/WATCH recovery categories and existing outbox oldest-pending age. A spike in 410 indicates
resource-version recovery; repeated stalled headers/unavailable outcomes or sustained source loss
should be checked against native API connectivity/permissions and target credential versions.
Server send duration ends at SignalR dispatch; it is not commit-to-visible browser latency.
`pole.realtime.commit_to_delivery.duration` starts at the outbox write of the change and ends there too; see
[delay of a change](observability.md#delay-of-a-change).
Optional aggregate client lifecycle reports are bounded, session-checked and rate limited, with
no workspace identities or retained payload. See [observability](observability.md).
