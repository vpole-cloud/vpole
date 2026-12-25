// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Query } from '@tanstack/react-query'
import { ApiError } from '../api/transport'
import { credentialExpiresAt, fingerprintCredential } from '../auth/credentialIdentity'
import {
  changeObservationContext,
  queryObservationContext,
  observationContextKey,
  isStorageContext,
  observationTopic,
  type ObservationContext,
  type RuntimeReadFence,
} from './runtimeContext'
import type { QuerySession } from '../data/querySession'
import type { RealtimeConnection } from './connection'
import { InvalidationScheduler } from './invalidationScheduler'
import { matchesPilotQuery } from './pilotQueries'
import {
  acceptsChange,
  boundedLifecycleCount,
  subscriptionKey,
  type RealtimeChange,
  type RealtimeCoverage,
  type RealtimeSubscription,
  type RealtimeStatus,
} from './types'

export type CoordinationMessage = {
  type: 'renewed' | 'session-revoked' | 'access-revoked'
  tenantId?: string
  /** The end of the shared session, with `renewed`. */
  expiresAtUtc?: string
}
interface Dependencies {
  bootstrap: (signal: AbortSignal, credential?: string) => Promise<{ expiresAtUtc: string }>
  connection: () => RealtimeConnection
  revoke: () => Promise<void>
  broadcast?: (message: CoordinationMessage) => void
  userId?: string
}

// Own one account connection independently of the workspace and its drafts.
export class RealtimeController {
  private listeners = new Set<() => void>()
  private interests = new Map<string, { request: RealtimeSubscription; owners: number }>()
  private coverage = new Set<string>()
  private lifecycleCounts = { reconnects: 0, fallbacks: 0 }
  private connectionLost = false
  private lifecycleEpoch = 0
  private lifecycleAttemptAt?: number
  private lifecycleReport?: {
    connection: RealtimeConnection
    epoch: number
    promise: Promise<void>
  }
  private blockedTenants = new Set<string>()
  private revoked = false
  private cookieMismatch = false
  private platformRevoked = false
  private credentialEpoch = 0
  private platformDenialEpoch = 0
  private deniedCredentialEpoch = -1
  private credentialFingerprint: Promise<string | undefined> = Promise.resolve(undefined)
  private credentialExpiry?: number
  private deniedFingerprints = new Map<string, number>()
  private pendingDenials = new Set<Promise<void>>()
  private restoreBarrierUntil = 0
  private platformAdminClaim = false
  private membershipEpoch = 0
  private searchEpochs = new Map<string, number>()
  private observationReads = new Map<
    string,
    RuntimeReadFence & { context: ObservationContext; hinted?: number }
  >()
  private knownMemberships?: Set<string>
  private epoch = 0
  private revision = 0
  private subscriptionEpoch = 0
  private snapshot = 0
  private connection?: RealtimeConnection
  private abort?: AbortController
  private retry?: ReturnType<typeof setTimeout>
  private expiry?: ReturnType<typeof setTimeout>
  private heartbeatTimer?: ReturnType<typeof setTimeout>
  private coverageTimer?: ReturnType<typeof setTimeout>
  private heartbeatCheck?: {
    connection: RealtimeConnection
    epoch: number
    followup: boolean
    promise: Promise<void>
  }
  private syncing?: { epoch: number; promise: Promise<void> }
  private scheduler: InvalidationScheduler
  private session: QuerySession
  private baseUrl: string
  private dependencies: Dependencies
  private credential?: string
  status: RealtimeStatus = 'offline'

  constructor(session: QuerySession, baseUrl: string, dependencies: Dependencies) {
    this.session = session
    this.baseUrl = baseUrl
    this.dependencies = dependencies
    this.scheduler = new InvalidationScheduler(session)
  }
  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }
  getSnapshot = () => this.snapshot
  updateCredential(credential?: string, platformAdminClaim = false) {
    // A claim loss can unmount every privileged interest before Subscribe has a
    // chance to report denial. Fence locally, recording the old admin identity.
    if (this.platformAdminClaim && !platformAdminClaim) this.revokePlatformAccess()
    if (credential !== this.credential) {
      this.credentialEpoch++
      this.credentialFingerprint = credential
        ? fingerprintCredential(credential)
        : Promise.resolve(undefined)
      this.credentialExpiry = credential ? credentialExpiresAt(credential) : undefined
      this.pruneDeniedFingerprints()
    }
    this.credential = credential
    this.platformAdminClaim = platformAdminClaim
  }
  setBroadcast(broadcast?: Dependencies['broadcast']) {
    this.dependencies.broadcast = broadcast
  }
  private publish() {
    this.snapshot++
    for (const listener of this.listeners) listener()
  }
  ownsApi(baseUrl: unknown) {
    return baseUrl === this.baseUrl
  }
  allowed(baseUrl: unknown, tenantId?: unknown) {
    return (
      baseUrl !== this.baseUrl ||
      (!this.revoked && (!tenantId || !this.blockedTenants.has(String(tenantId))))
    )
  }
  platformAllowed(baseUrl: unknown) {
    return baseUrl !== this.baseUrl || (!this.revoked && !this.platformRevoked)
  }
  searchEpoch(baseUrl: string, tenantId?: string) {
    return this.ownsApi(baseUrl) && tenantId ? (this.searchEpochs.get(tenantId) ?? 0) : 0
  }
  private advanceSearchEpoch(tenantId?: string) {
    if (tenantId) this.searchEpochs.set(tenantId, (this.searchEpochs.get(tenantId) ?? 0) + 1)
  }
  private observationAllowed(baseUrl: string, context: ObservationContext) {
    return isStorageContext(context)
      ? this.allowed(baseUrl) && this.platformAllowed(baseUrl)
      : this.allowed(baseUrl, context.tenantId)
  }
  observationReadState(baseUrl: string, context: ObservationContext): RuntimeReadFence {
    const state = this.ownsApi(baseUrl)
      ? this.observationReads.get(observationContextKey(context))
      : undefined
    return { epoch: state?.epoch ?? 0, floor: state?.floor ?? 0 }
  }
  beginObservationRead(baseUrl: string, context: ObservationContext): RuntimeReadFence {
    if (
      !this.ownsApi(baseUrl) ||
      !this.session.isActive() ||
      !this.observationAllowed(baseUrl, context)
    )
      throw new DOMException('Aborted', 'AbortError')
    this.pruneObservationReads()
    const key = observationContextKey(context)
    if (!this.observationReads.has(key))
      this.observationReads.set(key, { context, epoch: 0, floor: 0 })
    return this.observationReadState(baseUrl, context)
  }
  acceptObservationRead(
    baseUrl: string,
    context: ObservationContext,
    started: RuntimeReadFence,
    version: number | null | undefined,
    signal: AbortSignal,
  ) {
    const current = this.observationReadState(baseUrl, context)
    return (
      this.ownsApi(baseUrl) &&
      this.observationReads.has(observationContextKey(context)) &&
      this.session.isActive() &&
      this.observationAllowed(baseUrl, context) &&
      !signal.aborted &&
      started.epoch === current.epoch &&
      (version == null
        ? started.floor === 0 && current.floor === 0
        : Number.isSafeInteger(version) && version >= Math.max(started.floor, current.floor))
    )
  }
  private pruneObservationReads() {
    // Context floors live no longer than their scoped query cache. Removed revisions and
    // inactive snapshots expire with the existing query GC rather than growing a history.
    const cached = new Set(
      this.session.client
        .getQueryCache()
        .getAll()
        .flatMap((query) => {
          if (!this.matchesScope(query.queryKey, query.queryKey[4] as string)) return []
          const context = queryObservationContext(query.queryKey[4], query.queryKey.slice(5))
          return context ? [observationContextKey(context)] : []
        }),
    )
    for (const key of this.observationReads.keys())
      if (!cached.has(key)) this.observationReads.delete(key)
  }
  private advanceObservationReads(requests?: readonly RealtimeSubscription[]) {
    this.pruneObservationReads()
    let changed = false
    for (const state of this.observationReads.values())
      if (
        !requests ||
        requests.some((request) =>
          isStorageContext(state.context)
            ? request.topic === 'storage-observations' &&
              request.tenantId === undefined &&
              request.resourceId === state.context.targetId
            : request.topic === 'runtime-observations' &&
              request.tenantId === state.context.tenantId &&
              request.resourceId === state.context.deploymentId,
        )
      ) {
        state.epoch++
        changed = true
      }
    return changed
  }
  private recordObservationHint(change: RealtimeChange) {
    const context = changeObservationContext(change)
    if (!context) return false
    this.pruneObservationReads()
    const key = observationContextKey(context)
    const query = this.session.client
      .getQueryCache()
      .getAll()
      .some((query) => {
        const cachedContext = queryObservationContext(query.queryKey[4], query.queryKey.slice(5))
        return (
          this.matchesScope(
            query.queryKey,
            isStorageContext(context) ? undefined : context.tenantId,
          ) &&
          cachedContext !== undefined &&
          observationContextKey(cachedContext) === key
        )
      })
    if (!query) return false
    const state = this.observationReads.get(key) ?? {
      context,
      epoch: 0,
      floor: 0,
      hinted: undefined,
    }
    if (state.hinted !== undefined && change.observationVersion! <= state.floor) return false
    state.epoch++
    state.floor = Math.max(state.floor, change.observationVersion!)
    state.hinted = change.observationVersion
    this.observationReads.set(key, state)
    this.publish()
    return true
  }
  beginMembershipRead(baseUrl: string, userId: string) {
    if (
      !this.ownsApi(baseUrl) ||
      !userId ||
      userId !== this.dependencies.userId ||
      this.revoked ||
      !this.session.isActive()
    )
      throw new DOMException('Aborted', 'AbortError')
    return this.membershipEpoch
  }
  /** Whether a membership read begun at `epoch` is still current: no access change has followed. */
  membershipReadCurrent(baseUrl: string, userId: string, epoch: number) {
    return (
      this.ownsApi(baseUrl) &&
      epoch === this.membershipEpoch &&
      !this.revoked &&
      this.session.isActive() &&
      Boolean(userId) &&
      userId === this.dependencies.userId
    )
  }
  acceptMembershipSnapshot(
    baseUrl: string,
    userId: string,
    epoch: number,
    tenantIds: readonly string[],
    signal: AbortSignal,
  ) {
    if (signal.aborted || !this.membershipReadCurrent(baseUrl, userId, epoch)) return false
    const next = new Set(tenantIds)
    // Include inactive tenant cache owners, so a first authoritative read also removes old
    // membership evidence. User discovery and platform data have independent scopes.
    const previous =
      this.knownMemberships ??
      new Set(
        this.session.client
          .getQueryCache()
          .getAll()
          .filter(
            (query) =>
              this.matchesScope(query.queryKey, query.queryKey[4] as string | undefined) &&
              typeof query.queryKey[4] === 'string' &&
              query.meta?.authorizationScope !== 'user' &&
              query.queryKey[5] !== 'tenants',
          )
          .map((query) => String(query.queryKey[4])),
      )
    const removed = [...previous].filter((id) => !next.has(id))
    const restored = [...this.blockedTenants].filter((id) => next.has(id))
    this.knownMemberships = next
    for (const id of removed) {
      this.blockedTenants.add(id)
      this.clearTenant(id)
    }
    for (const id of restored) this.blockedTenants.delete(id)
    if (removed.length || restored.length) this.changedInterests()
    return true
  }
  covered(request: RealtimeSubscription) {
    return this.status === 'connected' && this.coverage.has(subscriptionKey(request))
  }
  register(request: RealtimeSubscription) {
    const key = subscriptionKey(request)
    const interest = this.interests.get(key)
    if (interest) interest.owners++
    else {
      this.interests.set(key, { request, owners: 1 })
      this.changedInterests()
    }
    return () => {
      const current = this.interests.get(key)
      if (current && --current.owners === 0) {
        this.interests.delete(key)
        this.changedInterests()
      }
    }
  }
  private changedInterests() {
    this.revision++
    this.scheduler.cancel()
    this.coverage.clear()
    this.publish()
    queueMicrotask(() => {
      void this.sync()
    })
  }
  private recordConnected() {
    // A renewal or a new credential replaces a healthy connection, which is not a reconnect.
    if (this.connectionLost)
      this.lifecycleCounts.reconnects = boundedLifecycleCount(this.lifecycleCounts.reconnects + 1)
    this.connectionLost = false
  }
  private loseCoverage() {
    if (this.coverage.size)
      this.lifecycleCounts.fallbacks = boundedLifecycleCount(this.lifecycleCounts.fallbacks + 1)
    this.coverage.clear()
  }
  private advanceLifecycleEpoch() {
    this.lifecycleEpoch++
    this.lifecycleReport = undefined
  }
  private clearClientLifecycle() {
    this.connectionLost = false
    this.lifecycleCounts = { reconnects: 0, fallbacks: 0 }
    this.advanceLifecycleEpoch()
  }
  private flushClientLifecycle(connection: RealtimeConnection) {
    // Optional diagnostics are separate from authentication, coverage and query work.
    if (
      this.revoked ||
      !this.session.isActive() ||
      this.connection !== connection ||
      this.status !== 'connected' ||
      !connection.reportLifecycle ||
      this.lifecycleReport ||
      (!this.lifecycleCounts.reconnects && !this.lifecycleCounts.fallbacks) ||
      (this.lifecycleAttemptAt !== undefined && Date.now() - this.lifecycleAttemptAt < 10000)
    )
      return
    const epoch = this.lifecycleEpoch
    // Accepted reports subtract their immutable submission only. A replacement
    // epoch retains counts and fences both subtraction and singleflight cleanup.
    const submitted = Object.freeze({ ...this.lifecycleCounts })
    const attempt = { connection, epoch, promise: Promise.resolve() }
    this.lifecycleAttemptAt = Date.now()
    this.lifecycleReport = attempt
    attempt.promise = (async () => {
      try {
        const accepted = await connection.reportLifecycle!(submitted)
        if (
          accepted === true &&
          this.lifecycleEpoch === epoch &&
          this.connection === connection &&
          this.session.isActive() &&
          !this.revoked
        ) {
          this.lifecycleCounts.reconnects = Math.max(
            0,
            this.lifecycleCounts.reconnects - submitted.reconnects,
          )
          this.lifecycleCounts.fallbacks = Math.max(
            0,
            this.lifecycleCounts.fallbacks - submitted.fallbacks,
          )
        }
      } catch {
        /* Older servers and diagnostic failures leave application behavior unchanged. */
      } finally {
        if (this.lifecycleReport === attempt) this.lifecycleReport = undefined
      }
    })()
  }
  private disconnect() {
    this.advanceLifecycleEpoch()
    this.loseCoverage()
    if (this.connection) this.advanceObservationReads()
    this.epoch++
    this.subscriptionEpoch++
    this.abort?.abort()
    clearTimeout(this.retry)
    clearTimeout(this.expiry)
    clearTimeout(this.heartbeatTimer)
    clearTimeout(this.coverageTimer)
    this.coverageTimer = undefined
    this.scheduler.cancel()
    this.status = 'offline'
    this.publish()
    const old = this.connection
    this.connection = undefined
    return old?.stop().catch(() => {}) ?? Promise.resolve()
  }
  private scheduleRenewal(
    expiresAtUtc: string,
    credentialExpiry: number | undefined,
    margin: number,
  ) {
    const sessionExpiresAt = Date.parse(expiresAtUtc)
    const remaining = sessionExpiresAt - Date.now()
    clearTimeout(this.expiry)
    // The server has just confirmed this session, so an end in the past means that the clock of
    // this computer is ahead. Another renewal would get the same end; the server closes the
    // connection at the real one.
    if (remaining < 1000) return
    // A session limited by the access token gains nothing from an early renewal with the same
    // token. Keep it until it expires; a new token replaces it before or after that.
    const limitedByCredential =
      credentialExpiry !== undefined && sessionExpiresAt >= credentialExpiry
    this.expiry = setTimeout(
      () => {
        void this.renew()
      },
      !limitedByCredential && remaining > margin ? remaining - margin : remaining,
    )
  }
  // Another tab renewed the shared session and normally renews it again 10 seconds before its end;
  // its message then replaces this timer. If that tab is gone, the first remaining one takes over.
  // The random part keeps several tabs from doing so at once. A message never causes a message.
  private scheduleTakeover(expiresAtUtc: string) {
    if (Date.parse(expiresAtUtc) - Date.now() > 10000)
      this.scheduleRenewal(expiresAtUtc, this.credentialExpiry, 3000 + Math.random() * 2000)
  }
  async renew(bootstrap = true, sharedExpiresAtUtc?: string) {
    if (this.revoked || this.cookieMismatch || !this.session.isActive()) return
    const stopped = this.disconnect()
    const epoch = this.epoch
    const valid = () => epoch === this.epoch && !this.revoked && this.session.isActive()
    const abort = new AbortController()
    this.abort = abort
    this.status = 'connecting'
    this.publish()
    try {
      await stopped
      if (!valid()) return
      if (bootstrap) {
        const credential = this.credential
        const credentialEpoch = this.credentialEpoch
        const denialEpoch = this.platformDenialEpoch
        const adminClaim = this.platformAdminClaim
        const identity = this.credentialFingerprint
        const expiresAt = this.credentialExpiry
        const session = await this.dependencies.bootstrap(abort.signal, credential)
        if (!valid()) return
        // Only this browser's fresh, current bearer bootstrap can restore denied authority.
        // Cookie reconnects, unchanged credentials and a response overtaken by denial cannot.
        if (this.platformRevoked && credential && adminClaim) {
          const [fingerprint] = await Promise.all([identity, Promise.all([...this.pendingDenials])])
          if (!valid()) return
          this.pruneDeniedFingerprints()
          if (
            fingerprint &&
            this.platformAdminClaim &&
            credentialEpoch === this.credentialEpoch &&
            denialEpoch === this.platformDenialEpoch &&
            credentialEpoch > this.deniedCredentialEpoch &&
            (expiresAt === undefined || expiresAt > Date.now()) &&
            Date.now() >= this.restoreBarrierUntil &&
            !this.deniedFingerprints.has(fingerprint)
          ) {
            this.platformRevoked = false
            this.changedInterests()
          }
        }
        this.scheduleRenewal(session.expiresAtUtc, expiresAt, 10000)
        this.dependencies.broadcast?.({ type: 'renewed', expiresAtUtc: session.expiresAtUtc })
      } else if (sharedExpiresAtUtc) this.scheduleTakeover(sharedExpiresAtUtc)
      const connection = this.dependencies.connection()
      this.connection = connection
      connection.onChanged((change) => {
        if (!valid()) return
        // A user hint can precede Subscribe's acknowledgement. Fence the older HTTP read
        // immediately; the scheduled resync and acknowledgement still use authoritative GETs.
        if (
          change.topic === 'tenant-access' &&
          change.resourceId === this.dependencies.userId &&
          [...this.interests.values()].some(({ request }) => acceptsChange(request, change))
        ) {
          this.membershipEpoch++
          this.scheduler.invalidate((key, meta) => this.matchesChange(key, change, meta))
          return
        }
        if (this.status !== 'connected') return
        const observation = observationTopic(change.topic)
        const accepted = this.requests().some(
          (request) => (observation || this.covered(request)) && acceptsChange(request, change),
        )
        if (accepted) {
          if (change.topic === 'deployment-targets') {
            const affected = [...this.observationReads.values()].filter(
              (state) =>
                isStorageContext(state.context) &&
                (!change.resourceId || state.context.targetId === change.resourceId),
            )
            for (const state of affected) state.epoch++
            if (affected.length) this.publish()
          }
          if (observation) {
            if (!this.recordObservationHint(change)) return
            // Native coverage can recover between heartbeats. A hint fences the read
            // immediately; only a fresh server acknowledgement restores coverage.
            this.scheduleCoverageCheck()
          }
          if (change.topic === 'search') {
            this.advanceSearchEpoch(change.tenantId)
            this.publish()
          }
          this.scheduler.invalidate((key, meta) => this.matchesChange(key, change, meta))
        }
      })
      connection.onSessionRevoked(() => {
        if (valid()) this.revokeAccess()
      })
      connection.onAccessRevoked((tenantId) => {
        if (!valid()) return
        if (tenantId) this.revokeAccess(tenantId)
        else this.revokePlatformAccess()
      })
      connection.onSubscriptionRevoked((subscription) => {
        if (valid()) this.revokeSubscription(subscription)
      })
      connection.onReconnecting(() => {
        if (valid()) {
          this.connectionLost = true
          this.advanceLifecycleEpoch()
          this.loseCoverage()
          this.subscriptionEpoch++
          this.advanceObservationReads()
          clearTimeout(this.heartbeatTimer)
          clearTimeout(this.coverageTimer)
          this.coverageTimer = undefined
          this.scheduler.cancel()
          this.status = 'connecting'
          this.publish()
        }
      })
      connection.onReconnected(() => {
        if (valid()) {
          this.recordConnected()
          this.status = 'connected'
          this.publish()
          this.scheduleHeartbeat()
          void this.sync()
        }
      })
      connection.onClose(() => {
        if (!valid()) return
        this.connectionLost = true
        this.advanceLifecycleEpoch()
        this.loseCoverage()
        clearTimeout(this.heartbeatTimer)
        clearTimeout(this.coverageTimer)
        this.coverageTimer = undefined
        this.advanceObservationReads()
        this.scheduler.cancel()
        this.status = 'offline'
        this.publish()
        this.retry = setTimeout(() => {
          void this.renew()
        }, 10000)
      })
      await connection.start()
      if (!valid()) {
        await connection.stop()
        return
      }
      this.recordConnected()
      this.status = 'connected'
      this.publish()
      this.scheduleHeartbeat()
      await this.sync()
    } catch (failure) {
      if (!valid()) return
      const stopped = this.disconnect()
      const retryEpoch = this.epoch
      await stopped
      if (retryEpoch !== this.epoch || this.revoked || !this.session.isActive()) return
      if (failure instanceof ApiError && failure.status === 409) this.cookieMismatch = true
      // Disabled servers and expired bearer credentials wait for the next credential change.
      if (!(failure instanceof ApiError && [401, 403, 404, 409].includes(failure.status)))
        this.retry = setTimeout(() => {
          if (retryEpoch === this.epoch) void this.renew()
        }, 10000)
    }
  }
  private matchesScope(key: readonly unknown[], tenantId?: string) {
    return (
      key[0] === 'pole' &&
      key[1] === this.session.identity &&
      key[2] === this.session.id &&
      key[3] === this.baseUrl &&
      key[4] === tenantId
    )
  }
  private requests() {
    return (
      [...this.interests.values()]
        .map((value) => value.request)
        .filter(
          (request) =>
            this.allowed(this.baseUrl, request.tenantId) &&
            (request.topic === 'tenant-access'
              ? request.tenantId === undefined &&
                Boolean(request.resourceId) &&
                request.resourceId === this.dependencies.userId
              : request.topic === 'runtime-observations'
                ? Boolean(request.tenantId && request.resourceId)
                : request.topic === 'storage-observations'
                  ? request.tenantId === undefined &&
                    Boolean(request.resourceId) &&
                    this.platformAllowed(this.baseUrl)
                  : request.tenantId !== undefined || this.platformAllowed(this.baseUrl)),
        )
        // Membership discovery must not be crowded out by a tree or retained resource tabs.
        .sort(
          (left, right) =>
            Number(right.topic === 'tenant-access') - Number(left.topic === 'tenant-access'),
        )
        .slice(0, 64)
    )
  }
  private matchesChange(
    key: readonly unknown[],
    change: RealtimeChange,
    meta?: Record<string, unknown>,
  ) {
    if (change.topic === 'tenant-access')
      return (
        Boolean(change.resourceId) &&
        change.resourceId === this.dependencies.userId &&
        this.matchesScope(key, change.resourceId) &&
        key[5] === 'tenants'
      )
    return this.matchesScope(key, change.tenantId) && matchesPilotQuery(key.slice(5), change, meta)
  }
  private acknowledge(
    requests: RealtimeSubscription[],
    acknowledgements: RealtimeCoverage[],
    resyncAll: boolean,
  ) {
    const requested = new Set(requests.map(subscriptionKey))
    const next = new Set(
      acknowledgements
        .filter((value) => value.covered && requested.has(subscriptionKey(value)))
        .map(subscriptionKey),
    )
    const resync = requests.filter(
      (request) =>
        next.has(subscriptionKey(request)) &&
        (resyncAll || !this.coverage.has(subscriptionKey(request))),
    )
    const changed =
      next.size !== this.coverage.size || [...next].some((key) => !this.coverage.has(key))
    const lostObservations = requests.filter(
      (request) =>
        observationTopic(request.topic) &&
        this.coverage.has(subscriptionKey(request)) &&
        !next.has(subscriptionKey(request)),
    )
    if ([...this.coverage].some((key) => !next.has(key)))
      this.lifecycleCounts.fallbacks = boundedLifecycleCount(this.lifecycleCounts.fallbacks + 1)
    this.coverage = next
    const searchResync = resync.filter((request) => request.topic === 'search')
    for (const tenantId of new Set(searchResync.map((request) => request.tenantId)))
      this.advanceSearchEpoch(tenantId)
    const observationResync = resync.filter((request) => observationTopic(request.topic))
    const observationsChanged = this.advanceObservationReads([
      ...observationResync,
      ...lostObservations,
    ])
    if (changed || searchResync.length || observationsChanged) this.publish()
    if (resync.length)
      this.scheduler.invalidate((key, meta) =>
        resync.some((request) => this.matchesChange(key, { version: 1, ...request }, meta)),
      )
  }
  private scheduleHeartbeat() {
    clearTimeout(this.heartbeatTimer)
    const connection = this.connection
    const epoch = this.epoch
    if (!connection || this.status !== 'connected') return
    this.heartbeatTimer = setTimeout(() => {
      void this.checkHeartbeat(connection, epoch)
    }, 10000)
  }
  private scheduleCoverageCheck() {
    if (this.coverageTimer !== undefined) return
    const connection = this.connection
    const epoch = this.epoch
    if (!connection || this.status !== 'connected') return
    this.coverageTimer = setTimeout(() => {
      this.coverageTimer = undefined
      if (this.requests().some((request) => observationTopic(request.topic)))
        void this.checkHeartbeat(connection, epoch)
    }, 250)
  }
  private async checkHeartbeat(connection: RealtimeConnection, epoch: number) {
    const connected = () =>
      this.epoch === epoch &&
      this.connection === connection &&
      this.status === 'connected' &&
      this.session.isActive()
    if (!connected()) return
    if (this.heartbeatCheck?.connection === connection && this.heartbeatCheck.epoch === epoch) {
      this.heartbeatCheck.followup = true
      return this.heartbeatCheck.promise
    }
    const check = { connection, epoch, followup: false, promise: Promise.resolve() }
    this.heartbeatCheck = check
    check.promise = (async () => {
      try {
        do {
          check.followup = false
          const subscriptionEpoch = this.subscriptionEpoch
          const revision = this.revision
          const current = () =>
            connected() &&
            this.subscriptionEpoch === subscriptionEpoch &&
            this.revision === revision
          try {
            const acknowledgements = await connection.heartbeat()
            if (current()) {
              this.acknowledge(this.requests(), acknowledgements, false)
              this.flushClientLifecycle(connection)
            }
          } catch {
            // A live WebSocket can outlast Redis. Clear coverage and reconnect through
            // ordinary bootstrap without treating transient failure as revocation.
            if (current()) {
              this.connectionLost = true
              await this.renew()
              return
            }
          }
        } while (check.followup && connected())
      } finally {
        if (this.heartbeatCheck === check) this.heartbeatCheck = undefined
        if (connected()) this.scheduleHeartbeat()
      }
    })()
    return check.promise
  }
  private sync() {
    const connection = this.connection
    const epoch = this.subscriptionEpoch
    if (this.syncing?.epoch === epoch) return this.syncing.promise
    if (!connection || this.status !== 'connected') return Promise.resolve()
    let revision = this.revision
    const run = async () => {
      do {
        revision = this.revision
        const requests = this.requests()
        const acknowledgements = requests.length
          ? await connection.subscribe(requests)
          : (await connection.unsubscribe(), [])
        if (epoch !== this.subscriptionEpoch || this.status !== 'connected') return
        if (revision !== this.revision) continue
        // An acknowledgement closes the connect/subscribe gap; HTTP remains authoritative.
        this.acknowledge(requests, acknowledgements, true)
        this.flushClientLifecycle(connection)
      } while (revision !== this.revision)
    }
    const promise = run()
      .catch(() => {
        if (epoch === this.subscriptionEpoch) {
          this.loseCoverage()
          this.publish()
        }
      })
      .finally(() => {
        if (this.syncing?.promise === promise) {
          this.syncing = undefined
          if (
            epoch === this.subscriptionEpoch &&
            this.status === 'connected' &&
            revision !== this.revision
          )
            void this.sync()
        }
      })
    this.syncing = { epoch, promise }
    return promise
  }
  revokeAccess(tenantId?: string, broadcast = true) {
    this.membershipEpoch++
    if (tenantId) this.blockedTenants.add(tenantId)
    else {
      this.revoked = true
      this.clearClientLifecycle()
    }
    this.scheduler.cancel()
    this.coverage.clear()
    this.publish()
    if (broadcast)
      this.dependencies.broadcast?.({
        type: tenantId ? 'access-revoked' : 'session-revoked',
        tenantId,
      })
    if (tenantId) {
      this.clearTenant(tenantId)
      this.refreshDiscovery()
      this.changedInterests()
    } else {
      const predicate = (query: Query) => query.queryKey[3] === this.baseUrl
      void this.session.client.cancelQueries({ predicate })
      this.session.client.removeQueries({ predicate })
      void this.disconnect()
    }
  }
  /**
   * A hidden or removed resource ends only its own subscription: the tenant stays usable. Coverage
   * is dropped so its reads poll again, and they refetch now; an authoritative 404 or 403 then
   * removes the resource from view. The interest stays registered and its next Subscribe is
   * acknowledged as uncovered while the resource stays hidden.
   */
  private revokeSubscription(subscription: RealtimeSubscription) {
    const key = subscriptionKey(subscription)
    if (!this.interests.has(key) || !this.allowed(this.baseUrl, subscription.tenantId)) return
    const observed = observationTopic(subscription.topic)
      ? this.advanceObservationReads([subscription])
      : false
    if (this.coverage.delete(key) || observed) this.publish()
    this.scheduler.invalidate((queryKey, meta) =>
      this.matchesChange(queryKey, { version: 1, ...subscription }, meta),
    )
  }
  private revokePlatformAccess(broadcast = true) {
    this.membershipEpoch++
    this.platformDenialEpoch++
    this.deniedCredentialEpoch = this.credentialEpoch
    if (this.credential) {
      const expiresAt = this.credentialExpiry ?? Infinity
      const pending = this.credentialFingerprint
        .then((fingerprint) => {
          if (!fingerprint) return
          this.pruneDeniedFingerprints()
          if (expiresAt <= Date.now()) return
          this.deniedFingerprints.set(fingerprint, expiresAt)
          // Bound unknown/long-lived token histories too. An evicted unexpired identity creates
          // a recovery barrier until its horizon, so an ABA replay cannot exploit eviction.
          if (this.deniedFingerprints.size > 64) {
            const [oldest, horizon] = this.deniedFingerprints.entries().next().value!
            this.deniedFingerprints.delete(oldest)
            this.restoreBarrierUntil = Math.max(this.restoreBarrierUntil, horizon)
          }
        })
        .finally(() => this.pendingDenials.delete(pending))
      this.pendingDenials.add(pending)
    }
    this.platformRevoked = true
    this.changedInterests()
    if (broadcast) this.dependencies.broadcast?.({ type: 'access-revoked' })
    const privileged = (query: Query) =>
      query.queryKey[3] === this.baseUrl &&
      query.queryKey[4] == null &&
      query.meta?.privileged === true
    void this.session.client.cancelQueries({ predicate: privileged })
    this.session.client.removeQueries({ predicate: privileged })
    this.refreshDiscovery()
  }
  private pruneDeniedFingerprints() {
    for (const [fingerprint, expiresAt] of this.deniedFingerprints)
      if (expiresAt <= Date.now()) this.deniedFingerprints.delete(fingerprint)
  }
  private refreshDiscovery() {
    const epoch = this.membershipEpoch
    const predicate = (query: Query) =>
      query.queryKey[3] === this.baseUrl && query.queryKey[5] === 'tenants'
    void this.session.client.cancelQueries({ predicate }).then(() => {
      // Keep the last authoritative list while revalidating. Clearing it would unmount
      // ordinary tenant workspaces on platform-only denial; affected tenant origins are
      // already synchronously blocked and cleared by a tenant-specific denial.
      if (epoch === this.membershipEpoch && !this.revoked && this.session.isActive())
        void this.session.client.invalidateQueries(
          { predicate, refetchType: 'active' },
          { cancelRefetch: false },
        )
    })
  }
  private clearTenant(tenantId: string) {
    const predicate = (query: Query) =>
      this.matchesScope(query.queryKey, tenantId) &&
      query.meta?.authorizationScope !== 'user' &&
      query.queryKey[5] !== 'tenants'
    void this.session.client.cancelQueries({ predicate })
    this.session.client.removeQueries({ predicate })
  }
  receive(message: CoordinationMessage) {
    if (message.type === 'renewed') {
      void this.renew(false, message.expiresAtUtc)
      return
    }
    if (message.type === 'access-revoked' && !message.tenantId) this.revokePlatformAccess(false)
    else this.revokeAccess(message.type === 'access-revoked' ? message.tenantId : undefined, false)
  }
  async logout() {
    this.revokeAccess()
    try {
      await this.dependencies.revoke()
    } catch {
      /* IdP logout must still complete when the API is offline. */
    }
  }
  dispose() {
    void this.disconnect()
    this.clearClientLifecycle()
  }
}
