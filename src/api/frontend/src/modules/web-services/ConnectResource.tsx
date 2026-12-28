// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState } from 'react'
import { fetchResourceEndpoints, fetchSecret } from '../../api'
import { ApiError } from '../../api/transport'
import { isResourceName, resourceNameRule } from '../../data/resourceName'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { Button, Field, Notice } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { endpointInterests } from '../operations/endpointRealtime'
import { fetchResourceCredentials } from '../secrets/api'
import { accessNameOf } from '../secrets/model'
import { secretPermissions } from '../secrets/permissions'
import { secretInterests } from '../secrets/realtime'
import {
  connectableKinds,
  connectionNameOf,
  mostBoundVariables,
  offeredValues,
  rowProblems,
  rowsOf,
  sameVariables,
  secretType,
  sourceKey,
  variablePrefix,
  type BoundVariable,
  type ServiceConnection,
  type VariableRow,
} from './connections'
import { webServiceType } from './pages'
import { ResourcePicker, type PickedResource } from './ResourcePicker'
import type { WebService } from './types'
import { connectionRefusal, useConnectionWrites, VariablesChanged } from './useConnectionWrites'
import { useWebServiceQuery } from './useWebServiceQuery'

const obstacles: Record<string, string> = {
  SourceHasNoPlacements: 'This service does not run yet. Deploy it first.',
  DestinationHasNoPlacement: 'This resource does not run yet. Its address appears when it does.',
  SourceUnsupported: 'A web service cannot start connections here.',
  DestinationUnsupported: 'This resource takes no connections.',
}

export type FormState = 'clean' | 'dirty' | 'saving'

interface FormProps {
  service: WebService
  connections: readonly ServiceConnection[]
  /** The variables that make the server refuse every change. */
  broken: readonly BoundVariable[]
  seesAll: boolean
  active: boolean
  /** A form that saves is not `dirty` for the reader, but it must stay too: its command ends with it. */
  onStateChange: (state: FormState) => void
  onChanged: () => Promise<unknown>
  onDone: (message: string) => void
  onCancel: () => void
}

/** Connects the service with a resource, or changes the variables of a connection that is `opened`. */
export function ConnectResource({
  opened,
  ...form
}: FormProps & { opened: ServiceConnection | undefined }) {
  const { navigation } = useAppServices()
  // A link, such as the way back from the creation of a database, can name the resource.
  const [picked, setPicked] = useState<PickedResource | null>(() => {
    const query = new URLSearchParams(navigation.search)
    const type = query.get('type') ?? ''
    const id = query.get('resource') ?? ''
    const known = type === secretType || Object.hasOwn(connectableKinds, type)
    return !opened && known && id ? { type, id, name: null } : null
  })
  const [first] = useState(opened)
  const [saving, setSaving] = useState(false)
  const { onStateChange } = form
  const reportState = useCallback(
    (state: FormState) => {
      setSaving(state === 'saving')
      onStateChange(state)
    },
    [onStateChange],
  )
  const connection =
    form.connections.find(({ id }) => id === (first?.id ?? picked?.id)) ?? opened ?? first
  const resource: PickedResource | null = first
    ? { type: first.type, id: first.id, name: connection?.name ?? null }
    : picked
  const pick = (next: PickedResource) => {
    setPicked(next)
    navigation.setSearch(new URLSearchParams({ type: next.type, resource: next.id }), {
      replace: true,
    })
  }
  return (
    <div className="connect-resource">
      <header>
        <h2 className="panel__title">
          {first
            ? `Connection to ${connection?.name ?? first.id}`
            : `Connect a resource to ${form.service.name}`}
        </h2>
      </header>
      <div className="create-layout connect-resource__columns">
        {!first && (
          <ResourcePicker
            service={form.service}
            active={form.active}
            picked={picked}
            connected={form.connections}
            // Another choice would replace the form and stop its command halfway.
            disabled={saving}
            onPick={pick}
          />
        )}
        {resource ? (
          <ConnectionForm
            key={resource.id}
            {...form}
            onStateChange={reportState}
            resource={resource}
            onPick={pick}
            connection={connection?.id === resource.id ? connection : undefined}
          />
        ) : (
          <div className="row-actions">
            <Button onClick={form.onCancel}>Cancel</Button>
          </div>
        )}
      </div>
    </div>
  )
}

function ConnectionForm({
  service,
  resource: { type, id, name: givenName },
  connection,
  broken,
  seesAll,
  active,
  onStateChange,
  onChanged,
  onDone,
  onCancel,
  onPick,
}: Omit<FormProps, 'connections'> & {
  resource: PickedResource
  onPick: (resource: PickedResource) => void
  connection: ServiceConnection | undefined
}) {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const isSecret = type === secretType
  const discovery = useWebServiceQuery(
    ['endpoints', type, id, webServiceType, service.id],
    (signal) =>
      fetchResourceEndpoints(api.baseUrl, type, id, credential(), api.tenantId, signal, {
        resourceType: webServiceType,
        resourceId: service.id,
      }),
    {
      active,
      enabled: !isSecret,
      interval: 20000,
      realtime: endpointInterests(
        api.tenantId,
        { resourceType: type, resourceId: id },
        { resourceType: webServiceType, resourceId: service.id },
      ),
    },
  )
  const secretsKey = isSecret ? ['secrets', 'detail', id] : ['secrets', 'credentials', type, id]
  const secrets = useWebServiceQuery(
    secretsKey,
    async (signal) =>
      isSecret
        ? [await fetchSecret(api.baseUrl, id, credential(), api.tenantId, signal)]
        : fetchResourceCredentials(api.baseUrl, { type, id }, credential(), api.tenantId, signal),
    { active, realtime: secretInterests(api.tenantId, secretsKey) },
  )
  // The command names the resource, so its own name counts and not the one that the list shows.
  const name = isSecret
    ? (givenName ?? secrets.resource?.[0]?.name)
    : discovery.resource?.displayName
  const inGroup = { resourceGroupId: service.resourceGroupId }
  const bound = new Set(connection?.secrets.map(({ secret }) => secret.id))
  const mayBind =
    tenant.can(secretPermissions.write, inGroup) &&
    // The password of a database gives everything in it, so sharing it needs more.
    (isSecret || tenant.can(secretPermissions.managedBindingsWrite, inGroup))
  const all = secrets.resource ?? []
  const sameScope = all.filter(
    (secret) =>
      secret.resourceGroupId === service.resourceGroupId &&
      secret.isolationScopeId === service.isolationScopeId,
  )
  const shareable = sameScope.filter(({ managedBy }) => managedBy?.sharingPolicy !== 'OwnerOnly')
  const usable = shareable.filter((secret) => bound.has(secret.id) || mayBind)

  const endpoints = discovery.resource?.endpoints ?? []
  const [chosenEndpoint, setChosenEndpoint] = useState<string | null>(null)
  const networks = connection?.networks.filter(({ status }) => status !== 'Deleting') ?? []
  const endpointId = chosenEndpoint ?? networks[0]?.endpointId ?? endpoints[0]?.id ?? ''
  const network = networks.find((item) => item.endpointId === endpointId)
  const endpoint = endpoints.find((item) => item.id === endpointId)
  const loading = (!isSecret && !discovery.resource) || !secrets.resource || !name

  const before = rowsOf(connection?.variables ?? [])
  const offers = offeredValues({ type, name: name ?? '' }, endpoint, usable)
  /** The saved variables and one row for each other value, which suggests a name in a new connection. */
  const initialRows = () => {
    const taken = new Set([
      ...Object.keys(service.spec.config.environmentVariables),
      ...Object.keys(service.spec.config.connectionEnvironmentReferences ?? {}),
      ...Object.keys(service.spec.config.secretEnvironmentReferences ?? {}),
    ])
    // A second database cannot take DB_HOST, so all its variables start with its own name.
    const prefix = offers.some((offer) => taken.has(offer.name))
      ? variablePrefix(name ?? '')
      : undefined
    const suggested = prefix
      ? offeredValues({ type, name: name ?? '' }, endpoint, usable, prefix)
      : offers
    const missing = suggested.filter(
      ({ source }) => !before.some((row) => sourceKey(row.source) === sourceKey(source)),
    )
    return [
      ...before,
      ...missing.map((offer) => ({
        id: `offer:${sourceKey(offer.source)}`,
        source: offer.source,
        name: before.length ? '' : offer.name,
      })),
    ]
  }
  const [edit, setEdit] = useState<{ before: VariableRow[]; rows: VariableRow[] } | null>(null)
  const rows = edit?.rows ?? initialRows()
  const [ownName, setOwnName] = useState<string | null>(null)
  /** The names that the reader gave to the access to a Secret, by the ID of the Secret. */
  const [ownAccess, setOwnAccess] = useState<Record<string, string>>({})
  const [moreOpen, setMoreOpen] = useState(false)
  const [tried, setTried] = useState(false)
  // A further endpoint of the same resource is a connection of its own.
  const connectionName =
    ownName ??
    connectionNameOf(service.name, networks.length ? `${name}-${endpointId}` : (name ?? ''))
  const dirty =
    edit !== null ||
    ownName !== null ||
    chosenEndpoint !== null ||
    Object.keys(ownAccess).length > 0
  const writes = useConnectionWrites(service, { allowed: true, seesAll }, onChanged)
  // A refusal is not read yet while the reader looks at something else, so the form keeps it.
  const state = writes.busy ? 'saving' : dirty || writes.error ? 'dirty' : 'clean'
  useEffect(() => {
    onStateChange(state)
  }, [state, onStateChange])
  // A form that is gone, such as after the loss of the permission, holds nothing.
  useEffect(() => () => onStateChange('clean'), [onStateChange])
  const change = (next: VariableRow[]) => {
    writes.clearError()
    setEdit({ before: edit?.before ?? before, rows: next })
  }
  const own = new Set((edit?.before ?? before).map((row) => row.name))
  const problems = rowProblems(service, rows, own)
  const filled = rows.filter((row) => row.name.trim())
  const opensNetwork = !isSecret && !network
  const newSecrets = usable.filter(
    (secret) =>
      !bound.has(secret.id) &&
      (isSecret ||
        filled.some(({ source }) => source.from === 'secret' && source.secretId === secret.id)),
  )
  const accesses = newSecrets.map((secret) => ({
    id: secret.id,
    name: secret.name,
    // The credentials of a resource have long generated names, so the name of the resource says more.
    accessName:
      ownAccess[secret.id] ??
      accessNameOf(
        service.name,
        isSecret || usable.length === 1 ? (name ?? '') : `${name}-${secret.name}`,
      ),
  }))
  const changesVariables = !sameVariables(before, rows)
  const boundElsewhere =
    Object.keys(service.spec.config.connectionEnvironmentReferences ?? {}).length +
    Object.keys(service.spec.config.secretEnvironmentReferences ?? {}).length -
    own.size
  const tooMany = boundElsewhere + filled.length > mostBoundVariables
  const nameProblem = opensNetwork && !isResourceName(connectionName) ? resourceNameRule : ''
  const accessProblem = accesses.some(({ accessName }) => !isResourceName(accessName))

  const reason = discovery.resource?.topology.reasonCode
  const obstacle = broken.length
    ? 'broken'
    : isSecret
      ? secrets.resource && !shareable.length
        ? 'A service can use only the secrets of its own group and isolation scope.'
        : secrets.resource && !usable.length
          ? 'Your access does not allow sharing this secret.'
          : null
      : discovery.resource && opensNetwork
        ? discovery.resource.topology.status === 'Ineligible'
          ? (obstacles[reason ?? ''] ?? 'The service cannot reach this resource at the moment.')
          : !endpoints.length
            ? 'This resource offers nothing to connect to yet.'
            : null
        : null
  const nothing = !opensNetwork && !newSecrets.length && !changesVariables
  const failure = writes.error ? connectionRefusal(writes.error) : ''
  const code = writes.error instanceof ApiError ? writes.error.code : ''
  const nameRefused = code === 'resource-connections.name-exists'
  // The Secrets are bound one after another, so the first one without access is the refused one.
  const accessRefused = code === 'secrets.binding-name-taken'
  const form = useRef<HTMLFormElement>(null)

  const submit = () => {
    if (writes.busy || loading || obstacle || !name) return
    setTried(true)
    if (Object.keys(problems).length || nameProblem || accessProblem || tooMany || nothing) {
      if (nameProblem || accessProblem) setMoreOpen(true)
      requestAnimationFrame(() =>
        form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      )
      return
    }
    void writes.connect(
      {
        resource: { type, id, name },
        endpointId: isSecret ? null : endpointId,
        connectionName,
        secrets: accesses,
        before: edit?.before ?? before,
        rows: filled,
      },
      () =>
        onDone(
          changesVariables
            ? `${name} is connected, and ${service.name} rolls out now.`
            : `${name} is connected to ${service.name}.`,
        ),
    )
  }
  const [shownError, setShownError] = useState<unknown>(null)
  if (writes.error !== shownError) {
    setShownError(writes.error)
    if (nameRefused || accessRefused) setMoreOpen(true)
    // The form goes on from what is saved now.
    if (writes.error instanceof VariablesChanged) setEdit(null)
  }
  const label = ({ source }: VariableRow) => {
    const known = offers.find((offer) => sourceKey(offer.source) === sourceKey(source))
    if (known) return known.label
    if (source.from === 'secret') return source.key
    const value = source.value === 'Configuration' ? source.key : source.value
    const other = endpoints.find(({ id }) => id === source.endpointId)
    return other && other.id !== endpointId ? `${value} of ${other.displayName}` : value
  }
  const replicas = service.placement?.fixedReplicas ?? 1
  const counts = {
    added: filled.filter((row) => !own.has(row.name.trim())).length,
    removed: [...own].filter((saved) => !filled.some((row) => row.name.trim() === saved)).length,
  }
  const missingPassword = !isSecret && shareable.some((secret) => !bound.has(secret.id)) && !mayBind
  const elsewhere = !isSecret && all.length > 0 && !sameScope.length

  if (loading)
    return discovery.failure || secrets.failure ? (
      <Notice tone="error">
        {discovery.failure || secrets.failure}{' '}
        <Button onClick={() => void Promise.all([discovery.refresh(), secrets.refresh()])}>
          Try again
        </Button>
      </Notice>
    ) : (
      <p role="status">Loading what this resource offers…</p>
    )
  // The password of a database works only together with the way to it, so both are one connection.
  const owner = isSecret ? all[0]?.managedBy : null
  if (owner)
    return (
      <Notice>
        <p>
          {owner.sharingPolicy === 'OwnerOnly' ||
          !Object.hasOwn(connectableKinds, owner.resourceType)
            ? `Only the resource that manages ${name} can use it.`
            : `${name} belongs to another resource. Connect that resource, and the service gets this secret with it.`}
        </p>
        <div className="row-actions">
          {owner.sharingPolicy !== 'OwnerOnly' &&
            Object.hasOwn(connectableKinds, owner.resourceType) && (
              <Button
                variant="primary"
                onClick={() =>
                  onPick({ type: owner.resourceType, id: owner.resourceId, name: null })
                }
              >
                Connect that resource
              </Button>
            )}
          <Button onClick={onCancel}>Cancel</Button>
        </div>
      </Notice>
    )
  return (
    <form
      ref={form}
      className="connect-resource__form"
      noValidate
      aria-label={`Connection to ${name}`}
      onSubmit={(event) => {
        event.preventDefault()
        submit()
      }}
    >
      <fieldset className="create-layout__fields" disabled={writes.busy}>
        <section className="panel" aria-label="Variables">
          <h2 className="panel__title">Variables for the application</h2>
          <p className="field__hint">
            {service.name} reads these names. Change them if the application expects others. An
            empty field adds no variable.
          </p>
          {endpoints.length > 1 && (
            <Field
              label="Endpoint"
              hint={networks.length ? 'Choose another one to connect it too.' : undefined}
            >
              <select
                className="field__control"
                value={endpointId}
                onChange={(event) => {
                  setChosenEndpoint(event.target.value)
                  setEdit(null)
                }}
              >
                {endpoints.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}, port {item.port}
                    {networks.some((known) => known.endpointId === item.id) && ' (connected)'}
                  </option>
                ))}
              </select>
            </Field>
          )}
          <div className="field-pair">
            {rows.map((row, index) => {
              const problem = (tried || own.has(row.name) || edit !== null) && problems[row.id]
              return (
                <div key={row.id} className="connection-variable">
                  <Field label={label(row)}>
                    <input
                      className="field__control"
                      autoComplete="off"
                      spellCheck={false}
                      maxLength={128}
                      placeholder="No variable"
                      aria-invalid={Boolean(problem)}
                      value={row.name}
                      onChange={(event) =>
                        change(
                          rows.map((item, at) =>
                            at === index ? { ...item, name: event.target.value } : item,
                          ),
                        )
                      }
                    />
                    {problem && <span className="field-error">{problem}</span>}
                  </Field>
                </div>
              )
            })}
          </div>
          {missingPassword && (
            <p className="field__hint">
              Your access does not allow sharing the password of {name}. An admin of the group can
              add it here.
            </p>
          )}
          {elsewhere && (
            <p className="field__hint">
              The password of {name} works only inside its own group and isolation scope, so the
              service gets the address alone.
            </p>
          )}
          {!isSecret && !all.length && (
            <p className="field__hint">
              {name} gives no password with a connection. If it needs one, connect the secret that
              holds it.
            </p>
          )}
        </section>
        {(opensNetwork || offers.length > 0) && (
          <Disclosure
            title="More settings"
            closed={
              [
                opensNetwork && `The connection is called ${connectionName}.`,
                accesses.length > 0 &&
                  `The access to the secret is called ${accesses[0].accessName}.`,
              ]
                .filter(Boolean)
                .join(' ') || 'Give one value a second name.'
            }
            open={moreOpen}
            onToggle={setMoreOpen}
          >
            {opensNetwork && (
              <Field label="Name of the connection" hint={resourceNameRule} required>
                <input
                  className="field__control"
                  autoComplete="off"
                  spellCheck={false}
                  value={connectionName}
                  aria-invalid={Boolean(nameProblem || nameRefused)}
                  onChange={(event) => {
                    writes.clearError()
                    setOwnName(event.target.value)
                  }}
                />
                {nameRefused && <span className="field-error">{failure}</span>}
              </Field>
            )}
            {accesses.map((access, index) => {
              const refused = accessRefused && index === 0
              return (
                <Field
                  key={access.id}
                  label={
                    accesses.length > 1
                      ? `Name of the access to ${access.name}`
                      : 'Name of the access to the secret'
                  }
                  hint={resourceNameRule}
                  required
                >
                  <input
                    className="field__control"
                    autoComplete="off"
                    spellCheck={false}
                    value={access.accessName}
                    aria-invalid={refused || !isResourceName(access.accessName)}
                    onChange={(event) => {
                      writes.clearError()
                      setOwnAccess({ ...ownAccess, [access.id]: event.target.value })
                    }}
                  />
                  {refused && <span className="field-error">{failure}</span>}
                </Field>
              )
            })}
            {offers.length > 0 && (
              <Field
                label="Give one value a second name"
                hint="For an application that reads the same value from two variables."
              >
                <select
                  className="field__control"
                  value=""
                  onChange={(event) => {
                    const offer = offers.find(
                      (item) => sourceKey(item.source) === event.target.value,
                    )
                    if (!offer) return
                    change([
                      ...rows,
                      { id: `more:${crypto.randomUUID()}`, source: offer.source, name: '' },
                    ])
                  }}
                >
                  <option value="">Choose a value</option>
                  {offers.map((offer) => (
                    <option key={sourceKey(offer.source)} value={sourceKey(offer.source)}>
                      {offer.label}
                    </option>
                  ))}
                </select>
              </Field>
            )}
          </Disclosure>
        )}
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will change">
        <h2 className="panel__title">What will change</h2>
        <dl className="create-summary">
          {opensNetwork && endpoint && (
            <div>
              <dt>Network</dt>
              <dd>
                {service.name} can reach {name} on port {endpoint.port}
              </dd>
            </div>
          )}
          {newSecrets.length > 0 && (
            <div>
              <dt>{isSecret ? 'Secret' : 'Password'}</dt>
              <dd>
                {service.name} can read {isSecret ? name : `the password of ${name}`}
              </dd>
            </div>
          )}
          {changesVariables && (
            <>
              <div>
                <dt>Variables</dt>
                <dd>
                  {[
                    counts.added && `${counts.added} added`,
                    counts.removed && `${counts.removed} removed`,
                  ]
                    .filter(Boolean)
                    .join(', ') || 'Other values under the same names'}
                </dd>
              </div>
              <div>
                <dt>New release</dt>
                <dd>
                  {replicas === 1
                    ? '1 instance is replaced'
                    : `${replicas} instances are replaced, one after another`}
                </dd>
              </div>
            </>
          )}
          {nothing && (
            <div>
              <dt>Nothing yet</dt>
              <dd>Name a variable to use this resource.</dd>
            </div>
          )}
        </dl>
        {obstacle === 'broken' ? (
          <Notice tone="warning">
            {broken.map((variable) => variable.name).join(', ')}{' '}
            {broken.length === 1 ? 'names' : 'name'} something that is not there any more, and vPole
            refuses to change the service until {broken.length === 1 ? 'it is' : 'they are'}{' '}
            removed.{' '}
            <a href={navigation.href('web-services', service.id, 'connections')}>
              Remove {broken.length === 1 ? 'it' : 'them'} first
            </a>
          </Notice>
        ) : (
          obstacle && <Notice tone="warning">{obstacle}</Notice>
        )}
        {tooMany && (
          <Notice tone="error">
            A service can have up to {mostBoundVariables} variables from connections and secrets.
          </Notice>
        )}
        {failure && (
          <Notice tone="error">
            {failure}
            {writes.done.length > 0 &&
              ` ${writes.done.includes('network') ? 'The network access is open' : 'The access to the secret is given'} already. The next press does only the rest.`}
          </Notice>
        )}
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={writes.busy || Boolean(obstacle) || nothing}
          >
            {writes.busy
              ? 'Connecting…'
              : connection && !opensNetwork && !newSecrets.length
                ? 'Save and roll out'
                : 'Connect'}
          </Button>
          <Button disabled={writes.busy} onClick={onCancel}>
            Cancel
          </Button>
        </div>
      </section>
    </form>
  )
}
