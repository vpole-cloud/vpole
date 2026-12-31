// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { FunctionSpec } from '../../src/modules/functions/types'
import type { FakePoleApi } from './fakePoleApi'
import { functionApp, functionPages, functionRelease, type Release } from './functions'
import { placement, registration, running, type resourceGroup, type webService } from './resources'
import { secretProjection, secretUsage, tenantSecret } from './secrets'
import { page } from './world'

type Group = ReturnType<typeof resourceGroup>
type Endpoint = typeof postgresEndpoint
type Resource = {
  id: string
  name: string
  placement: ReturnType<typeof placement>
  endpoints?: Endpoint[]
}
type Service = ReturnType<typeof webService>
/** The application that uses the resources: a web service, unless it has another type. */
type Source = { type?: string; id: string; name: string; resourceGroupId: string }
export type Secret = ReturnType<typeof tenantSecret>

/** What an update sends: names instead of IDs. */
export interface WrittenService {
  spec: Omit<Service['spec'], 'config'> & {
    config: {
      environmentVariables: Record<string, string>
      portMappings: Service['spec']['config']['portMappings']
      connectionEnvironmentReferences: Record<
        string,
        { connection: string | null; valueKind: 'Host' | 'Port' | 'Configuration' }
      >
      secretEnvironmentReferences: Record<string, { secret: string; key: string }>
    }
  }
}

export const postgresEndpoint = {
  id: 'postgres',
  displayName: 'PostgreSQL read/write',
  protocol: 'postgresql',
  transport: 'TCP',
  port: 5432,
  configuration: [{ key: 'database', displayName: 'Database', value: 'postgres' }],
}

/** The credentials that a database makes for itself. */
export const databasePassword = (
  id: string,
  group: { id: string; defaultIsolationScopeId: string },
  database: { id: string; name: string },
) =>
  tenantSecret(id, group, {
    name: `${database.name}-app`,
    keyNames: ['username', 'password'],
    managedBy: {
      resourceType: 'pole/postgresql',
      resourceId: database.id,
      bindingId: `owner-${id}`,
      purpose: 'ApplicationCredentials',
      sharingPolicy: 'Shareable',
    },
  })

export const network = (
  id: string,
  source: Source,
  to: { id: string; name: string; type?: string; group: string },
  changes: Record<string, unknown> = {},
) => ({
  id,
  name: `${source.name}-${to.name}`,
  sourceResourceType: source.type ?? 'pole/web-service',
  sourceResourceId: source.id,
  sourceResourceGroupId: source.resourceGroupId,
  destinationResourceType: to.type ?? 'pole/postgresql',
  destinationResourceId: to.id,
  destinationResourceGroupId: to.group,
  endpointId: 'postgres',
  status: 'Applied',
  suspension: null as object | null,
  generation: 1,
  targets: [
    {
      phase: 'Apply',
      status: 'Applied',
      host: `${to.name}.pole.svc`,
      port: 5432,
      failureCode: null as string | null,
    },
  ],
  gitOps: null as object | null,
  ...changes,
})
type Network = ReturnType<typeof network>

interface Connected {
  databases?: Resource[]
  secrets?: Secret[]
  networks?: Network[]
  /** The Secrets that the application may use. */
  bound?: string[]
}

/**
 * The connections and Secrets of one application. The fake keeps them, so the pages see the result of each command.
 */
function accessOf(
  api: FakePoleApi,
  group: Group,
  first: Source & { placement: Service['placement'] },
  { databases = [], secrets = [], networks = [], bound = [] }: Connected,
) {
  const type = first.type ?? 'pole/web-service'
  const state = { networks: [...networks], bound: [...bound] }
  const all = [
    ...databases.map((item) => registration('pole/postgresql', item, item.placement)),
    registration(type, first, first.placement),
    ...secrets.map((item) => registration('pole/secret', item)),
  ]
  api.on('GET', `/api/v1/resource-groups/${group.id}/resources`, (request) => {
    const search = (request.query.get('search') ?? '').toLowerCase()
    const type = request.query.get('resourceType')
    return {
      body: page(
        request,
        all.filter(
          ({ displayName, resourceTypeId }) =>
            displayName.toLowerCase().includes(search) && (!type || type === resourceTypeId),
        ),
      ),
    }
  })
  for (const item of databases)
    running(
      api,
      'pole/postgresql',
      item,
      group.id,
      [item.placement],
      item.endpoints ?? [postgresEndpoint],
    )
  api.on('GET', '/api/v1/resource-connections', (request) => {
    const body = page(request, state.networks)
    // A deleted connection stays in the list until the cluster has closed the way.
    state.networks = state.networks.filter(({ status }) => status !== 'Deleting')
    return { body }
  })
  const end = (type: string, id: string, groupId: string) => ({
    resourceType: type,
    resourceId: id,
    name: databases.find((item) => item.id === id)?.name ?? (id === first.id ? first.name : null),
    resourceGroupId: groupId,
  })
  api.on('GET', `/api/v1/resource-groups/${group.id}/connections`, (request) => ({
    body: page(
      request,
      state.networks.map((item) => ({
        id: item.id,
        name: item.name,
        source: end(type, first.id, group.id),
        destination: end(
          item.destinationResourceType,
          item.destinationResourceId,
          item.destinationResourceGroupId,
        ),
        // This list sums up the targets, unlike the one of a service.
        status: item.targets.length ? 'Applied' : 'Pending',
        failureCode: null,
        suspension: null,
      })),
    ),
  }))
  const binding = (secret: Secret) => ({
    ...secretUsage(first).binding,
    consumerType: type,
    id: `binding-${secret.id}`,
    name: `access-${secret.id}`,
  })
  api.on('GET', '/api/v1/secret-bindings', () => ({
    body: {
      items: secrets
        .filter(({ id }) => state.bound.includes(id))
        .map((secret) => ({
          secret,
          binding: binding(secret),
          projections: [secretProjection(first.placement, { bindingId: binding(secret).id })],
        })),
      nextCursor: null,
    },
  }))
  api.on('GET', '/api/v1/secrets', (request) => {
    const owner = request.query.get('ownerId')
    return {
      body: {
        items: secrets.filter(
          (item) =>
            !owner ||
            (item as { managedBy?: { resourceId: string } }).managedBy?.resourceId === owner,
        ),
        nextCursor: null,
      },
    }
  })
  for (const secret of secrets) {
    api.json('GET', `/api/v1/secrets/${secret.id}`, secret)
    api.on('POST', `/api/v1/secrets/${secret.name}/bindings`, () => {
      state.bound.push(secret.id)
      return { status: 200, body: { id: secret.id, revision: secret.revision + 1 } }
    })
    api.on('DELETE', `/api/v1/secrets/${secret.name}/bindings/access-${secret.id}`, () => {
      state.bound = state.bound.filter((id) => id !== secret.id)
      return { status: 204 }
    })
  }
  const deletes = (item: Network) =>
    api.on('DELETE', `/api/v1/resource-connections/${item.name}`, () => {
      state.networks = state.networks.map((known) =>
        known.id === item.id ? { ...known, status: 'Deleting' } : known,
      )
      return { status: 202, body: { id: item.id, status: 'Deleting', generation: 2 } }
    })
  state.networks.forEach(deletes)
  api.on('POST', '/api/v1/resource-connections', ({ body }) => {
    const { name, destination, endpoint } = body as {
      name: string
      destination: { name: string }
      endpoint: string
    }
    const to = databases.find((item) => item.name === destination.name)
    if (!to)
      return {
        status: 404,
        body: { title: 'The destination was not found', status: 404 },
      }
    const created = network(
      state.networks.some(({ id }) => id === 'network-new') ? 'network-new-2' : 'network-new',
      first,
      { ...to, group: group.id },
      {
        name,
        endpointId: endpoint,
        status: 'Pending',
        // The first read has the address already, and the cluster opens the way later.
        targets: network('', first, { ...to, group: group.id }).targets.map((target) => ({
          ...target,
          status: 'Pending',
          port: (to.endpoints ?? [postgresEndpoint]).find((item) => item.id === endpoint)!.port,
        })),
      },
    )
    state.networks.push(created)
    deletes(created)
    const { id, endpointId, generation, status } = created
    return { status: 202, body: { id, name, endpointId, generation, status } }
  })
  return state
}

/** The same with one web service. A save with a variable whose connection or Secret is gone is refused. */
export function connectionsOf(
  api: FakePoleApi,
  group: Group,
  first: Service,
  { secrets = [], ...connected }: Connected,
) {
  const state = Object.assign(accessOf(api, group, first, { secrets, ...connected }), {
    service: first,
  })
  /** A read names what is there now. */
  const named = ({ spec, ...service }: Service) => {
    const { connectionEnvironmentReferences = {}, secretEnvironmentReferences = {} } = spec.config
    const nameOf = (items: { id: string; name: string }[], id: string) =>
      items.find((item) => item.id === id)?.name ?? null
    return {
      ...service,
      spec: {
        ...spec,
        config: {
          ...spec.config,
          connectionEnvironmentReferences: Object.fromEntries(
            Object.entries(connectionEnvironmentReferences).map(([variable, value]) => [
              variable,
              { ...value, connection: nameOf(state.networks, value.connectionId) },
            ]),
          ),
          secretEnvironmentReferences: Object.fromEntries(
            Object.entries(secretEnvironmentReferences).map(([variable, value]) => [
              variable,
              { ...value, secret: nameOf(secrets, value.secretId) },
            ]),
          ),
        },
      },
    }
  }
  api.on('GET', `/api/v1/web-services/${first.id}`, () => ({ body: named(state.service) }))
  api.on('PUT', `/api/v1/web-services/${first.name}`, ({ body }) => {
    const { spec } = body as WrittenService
    const refuse = (reasonCode: string) => ({
      status: 409,
      body: {
        title: 'A configured dependency is unavailable',
        status: 409,
        code: 'web-services.dependency-unavailable',
        reasonCode,
      },
    })
    const saved = state.service.spec
    const connections = Object.entries(spec.config.connectionEnvironmentReferences).map(
      ([variable, { connection, ...value }]) => {
        // Without a name the variable keeps what it uses.
        const kept = saved.config.connectionEnvironmentReferences?.[variable]
        const known = state.networks.find(
          ({ id, name, status }) =>
            status !== 'Deleting' &&
            (connection === null ? id === kept?.connectionId : name === connection),
        )
        return [variable, known && { connectionId: known.id, connection: known.name, ...value }]
      },
    )
    if (connections.some(([, value]) => !value)) return refuse('ConnectionUnavailable')
    const uses = Object.entries(spec.config.secretEnvironmentReferences).map(
      ([variable, { secret, key }]) => {
        const known = secrets.find(({ id, name }) => name === secret && state.bound.includes(id))
        return [variable, known && { secretId: known.id, secret: known.name, key }]
      },
    )
    if (uses.some(([, value]) => !value)) return refuse('SecretBindingUnavailable')
    state.service = {
      ...state.service,
      spec: {
        ...saved,
        ...spec,
        config: {
          ...spec.config,
          connectionEnvironmentReferences: Object.fromEntries(connections),
          secretEnvironmentReferences: Object.fromEntries(uses),
        },
      },
      activeRevision: state.service.activeRevision + 1,
      configurationRevision: state.service.configurationRevision + 1,
    }
    const { id, activeRevision, placement } = state.service
    return { status: 202, body: { id, resourceRevision: activeRevision, placement } }
  })
  return state
}

/** What a function sends when it is saved: the names of Secrets. */
export interface WrittenFunction {
  spec: FunctionSpec
  tags: string[]
}

/**
 * The same with one function, whose releases are newest first. A save starts the next release, and the test decides
 * with `settle` how it ends.
 */
export function functionConnectionsOf(
  api: FakePoleApi,
  group: Group,
  id: string,
  releases: Release[],
  {
    app: changes,
    secrets = [],
    ...connected
  }: Connected & { app?: Parameters<typeof functionApp>[3] } = {},
) {
  const appOf = (all: Release[]) => functionApp(id, group, all, changes)
  const pages = functionPages(api, group, { app: appOf(releases), releases })
  const { name } = pages.state.app
  const access = accessOf(
    api,
    group,
    {
      type: 'pole/function-app',
      id,
      name,
      resourceGroupId: group.id,
      placement: placement(id, group),
    },
    { secrets, ...connected },
  )
  /** What the next reads answer. */
  const now = (...next: Release[]) => {
    pages.state.releases = next
    pages.state.app = appOf(next)
  }
  const refuse = (status: number, code: string) => ({
    status,
    headers: { 'Content-Type': 'application/problem+json' },
    body: { status, title: 'Server title', code },
  })
  /** Somebody saved these variables: the next release starts with them. */
  const start = (configuration: Release['spec']['configuration']) => {
    const [newest] = pages.state.releases
    const next = functionRelease(
      id,
      newest.revisionNumber + 1,
      newest.spec.handlers,
      { type: 'provisioning', startFailures: null },
      { image: newest.spec.image, configuration },
    )
    now(next, ...pages.state.releases)
    return next
  }
  api.on('PUT', `/api/v1/function-apps/${name}`, ({ body, headers }) => {
    const { app, releases: all } = pages.state
    if (headers['if-match'] !== `"${id}.${app.revision}"`)
      return refuse(412, 'function-apps.version-changed')
    if (all[0].status.type === 'provisioning')
      return refuse(409, 'function-apps.pending-revision.exists')
    const { environmentVariables, secretReferences } = (body as WrittenFunction).spec.configuration
    const references = Object.entries(secretReferences).map(([variable, { secret, key }]) => {
      const known = secrets.find((item) => item.name === secret && access.bound.includes(item.id))
      return [variable, known && { secretId: known.id, secret, key }] as const
    })
    if (references.some(([, reference]) => !reference))
      return refuse(409, 'function-apps.secret-reference-unavailable')
    const next = start({
      environmentVariables,
      secretReferences: Object.fromEntries(
        references,
      ) as Release['spec']['configuration']['secretReferences'],
    })
    return {
      status: 202,
      body: {
        functionAppId: id,
        revisionId: next.id,
        revisionNumber: next.revisionNumber,
        placement: placement(id, group, { status: 'Pending' }),
      },
    }
  })
  return Object.assign(access, {
    address: `${pages.address}/connections`,
    now,
    start,
    /** The newest release becomes live, or fails and leaves the one before. */
    settle: (how: 'live' | 'failed') => {
      const [newest, ...older] = pages.state.releases
      if (how === 'live')
        now(
          { ...newest, status: { type: 'active', readyAtUtc: '2026-11-02T09:00:00Z' } },
          ...older.map((item) =>
            item.status.type === 'active'
              ? {
                  ...item,
                  status: { type: 'retired' as const, readyAtUtc: item.status.readyAtUtc },
                }
              : item,
          ),
        )
      else
        now(
          {
            ...newest,
            status: {
              type: 'failed',
              failure: {
                code: 'readiness',
                message: 'The container answered nothing.',
                reason: null,
              },
            },
          },
          ...older,
        )
    },
  })
}
