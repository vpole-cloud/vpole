// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from '../../api/transport'
import { isResourceName, resourceNameRule } from '../../data/resourceName'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { Button, Field, Notice } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { fetchResourceEndpoints } from '../operations/api'
import { endpointInterests } from '../operations/endpointRealtime'
import { fetchResourceCredentials, fetchSecret } from '../secrets/api'
import { accessNameOf } from '../secrets/model'
import { secretPermissions } from '../secrets/permissions'
import { secretInterests } from '../secrets/realtime'
import { VariablesChanged, type ConnectCommand, type ConnectStep, hasNoAnswer } from './commands'
import {
  connectableKinds,
  connectionNameOf,
  offeredValues,
  rowsOf,
  sameVariables,
  secretType,
  sourceKey,
  suspendedVariables,
  variablePrefix,
  type BoundVariable,
  type ConnectedResource,
  type ConnectionSource,
  type OfferedValue,
  type VariableRow,
  type VariableSource,
} from './model'
import { ResourcePicker, type PickedResource } from './ResourcePicker'

const list = new Intl.ListFormat('en-GB')
const obstacles = (noun: string): Record<string, string> => ({
  SourceHasNoPlacements: `This ${noun} does not run yet. Deploy it first.`,
  DestinationHasNoPlacement: 'This resource does not run yet. Its address appears when it does.',
  SourceDeleted: `This ${noun} is deleted, so it starts no new connections.`,
  SourceUnsupported: `This ${noun} cannot start connections here.`,
  DestinationUnsupported: 'This resource takes no connections.',
})

export type FormState = 'clean' | 'dirty' | 'saving'

/** The variables of the application, as far as the form has to know them. */
export interface SourceVariables {
  /** The names of all of them. */
  taken: ReadonlySet<string>
  /** What the server would refuse, by the ID of the row. `own` are the names that this connection already has. */
  problems: (
    rows: readonly VariableRow[],
    own: ReadonlySet<string>,
    /** The value that the resource has now, as far as the form knows it. */
    valueOf: (source: VariableSource) => string | undefined,
  ) => Record<string, string>
  /**
   * Whether it has this variable with this value already, for an application whose variables do not name the
   * connection. Without it every change is a new variable.
   */
  has?: (row: VariableRow, valueOf: (source: VariableSource) => string | undefined) => boolean
  /** Why it cannot have so many. */
  tooMany?: (rows: readonly VariableRow[], own: ReadonlySet<string>) => string | undefined
}

/** The commands of the form. They belong to its caller, because each application saves its variables differently. */
export interface ConnectWrites {
  busy: boolean
  error: unknown
  /** The steps that the last press did. */
  done: readonly ConnectStep[]
  clearError: () => void
  /** `released` is false when the variables were saved already. */
  connect: (command: ConnectCommand, accepted: (released: boolean) => void) => void
  /** What an error says. */
  refusal: (error: unknown) => string
}

export interface ConnectResourceProps {
  source: ConnectionSource
  connections: readonly ConnectedResource[]
  variables: SourceVariables
  writes: ConnectWrites
  /** What happens to the instances when the variables change. */
  rollout: string
  /** What starts after a change of the variables, for the message. */
  started: string
  saveLabel: string
  /** Why the variables cannot change now. */
  blocked?: string
  /** The list of connections. */
  listHref: string
  /** The variables that make the server refuse every change. */
  broken: readonly BoundVariable[]
  active: boolean
  /** A form that saves is not `dirty` for the reader, but it must stay too: its command ends with it. */
  onStateChange: (state: FormState) => void
  onDone: (message: string) => void
  onCancel: () => void
}

/** Connects the application with a resource, or changes the variables of a connection that is `opened`. */
export function ConnectResource({
  opened,
  ...form
}: ConnectResourceProps & { opened: ConnectedResource | undefined }) {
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
  const { onStateChange, writes } = form
  const { clearError } = writes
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
    // The refusal is about the resource before.
    clearError()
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
            : `Connect a resource to ${form.source.name}`}
        </h2>
      </header>
      <div className="create-layout connect-resource__columns">
        {!first && (
          <ResourcePicker
            source={form.source}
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
            suspended={suspendedVariables(form.broken, form.connections)}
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
  source,
  variables,
  writes,
  rollout,
  started,
  saveLabel,
  blocked,
  listHref,
  resource: { type, id, name: givenName },
  connection,
  broken,
  suspended,
  active,
  onStateChange,
  onDone,
  onCancel,
  onPick,
}: Omit<ConnectResourceProps, 'connections'> & {
  /** Those of `broken` whose resource can still be restored. */
  suspended: readonly BoundVariable[]
  resource: PickedResource
  onPick: (resource: PickedResource) => void
  connection: ConnectedResource | undefined
}) {
  const { api, tenant } = useAppServices()
  const { credential } = useApiScope(api)
  const isSecret = type === secretType
  const scope = [api.baseUrl, api.tenantId]
  const asSource = { resourceType: source.type, resourceId: source.id }
  const discovery = useScopedQuery({
    scope,
    key: ['endpoints', type, id, source.type, source.id],
    active,
    enabled: !isSecret,
    interval: 20000,
    realtime: endpointInterests(api.tenantId, { resourceType: type, resourceId: id }, asSource),
    load: (signal) =>
      fetchResourceEndpoints(api.baseUrl, type, id, credential(), api.tenantId, signal, asSource),
  })
  const secretsKey = isSecret ? ['secrets', 'detail', id] : ['secrets', 'credentials', type, id]
  const secrets = useScopedQuery({
    scope,
    key: secretsKey,
    active,
    realtime: secretInterests(api.tenantId, secretsKey),
    load: async (signal) =>
      isSecret
        ? [await fetchSecret(api.baseUrl, id, credential(), api.tenantId, signal)]
        : fetchResourceCredentials(api.baseUrl, { type, id }, credential(), api.tenantId, signal),
  })
  // The command names the resource, so its own name counts and not the one that the list shows.
  const name = isSecret
    ? (givenName ?? secrets.resource?.[0]?.name)
    : discovery.resource?.displayName
  const inGroup = { resourceGroupId: source.resourceGroupId }
  const bound = new Set(connection?.secrets.map(({ secret }) => secret.id))
  const mayBind =
    tenant.can(secretPermissions.write, inGroup) &&
    // The password of a database gives everything in it, so sharing it needs more.
    (isSecret || tenant.can(secretPermissions.managedBindingsWrite, inGroup))
  const all = secrets.resource ?? []
  const sameScope = all.filter(
    (secret) =>
      secret.resourceGroupId === source.resourceGroupId &&
      (source.isolationScopeId === undefined ||
        secret.isolationScopeId === source.isolationScopeId),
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
    // Who copied the host chose the names of the other values of the network too.
    const copied = Boolean(network && connection?.copied?.length)
    const suggests = ({ source }: OfferedValue) =>
      !before.length && !(copied && source.from === 'network')
    // A second database cannot take DB_HOST, so all its variables start with its own name.
    const prefix = offers.some((offer) => suggests(offer) && variables.taken.has(offer.name))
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
        name: suggests(offer) ? offer.name : '',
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
    connectionNameOf(source.name, networks.length ? `${name}-${endpointId}` : (name ?? ''))
  const dirty =
    edit !== null ||
    ownName !== null ||
    chosenEndpoint !== null ||
    Object.keys(ownAccess).length > 0
  // A form that is gone, such as after the loss of the permission, holds nothing.
  useEffect(() => () => onStateChange('clean'), [onStateChange])
  const change = (next: VariableRow[]) => {
    writes.clearError()
    setEdit({ before: edit?.before ?? before, rows: next })
  }
  const own = new Set((edit?.before ?? before).map((row) => row.name))
  const valueOf = (source: VariableSource) => {
    if (source.from === 'secret') return undefined
    const at = endpoints.find((item) => item.id === source.endpointId)
    return source.value === 'Configuration'
      ? at?.configuration.find(({ key }) => key === source.key)?.value
      : source.value === 'Port'
        ? at && String(at.port)
        : networks
            .find((item) => item.endpointId === source.endpointId)
            ?.targets.find(({ phase }) => phase === 'Apply')?.host
  }
  const problems = variables.problems(rows, own, valueOf)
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
        source.name,
        isSecret || usable.length === 1 ? (name ?? '') : `${name}-${secret.name}`,
      ),
  }))
  const changesVariables = !sameVariables(before, rows)
  const counts = {
    added: filled.filter((row) => !own.has(row.name.trim()) && !variables.has?.(row, valueOf))
      .length,
    removed: [...own].filter((saved) => !filled.some((row) => row.name.trim() === saved)).length,
  }
  const releases =
    changesVariables &&
    (!variables.has || counts.removed > 0 || filled.some((row) => !variables.has!(row, valueOf)))
  const tooMany = variables.tooMany?.(filled, own)
  const nameProblem = opensNetwork && !isResourceName(connectionName) ? resourceNameRule : ''
  const accessProblem = accesses.some(({ accessName }) => !isResourceName(accessName))

  const reason = discovery.resource?.topology.reasonCode
  const gone = broken.filter((variable) => !suspended.includes(variable))
  const obstacle = broken.length
    ? 'broken'
    : isSecret
      ? secrets.resource && !shareable.length
        ? `A ${source.noun} can use only the secrets of its own group and isolation scope.`
        : secrets.resource && !usable.length
          ? 'Your access does not allow sharing this secret.'
          : null
      : discovery.resource && opensNetwork
        ? discovery.resource.topology.status === 'Ineligible'
          ? (obstacles(source.noun)[reason ?? ''] ??
            `The ${source.noun} cannot reach this resource at the moment.`)
          : !endpoints.length
            ? type === 'pole/web-service'
              ? `${name} has no port that another resource can reach. It may work in the background.`
              : 'This resource offers nothing to connect to yet.'
            : null
        : null
  const waits = releases ? blocked : undefined
  const nothing = !opensNetwork && !newSecrets.length && !changesVariables
  // A change of the form clears the error, so what the failed request wanted is there: only its answer was lost.
  const complete = nothing && !obstacle && hasNoAnswer(writes.error)
  // A refusal is not read yet while the reader looks at something else, so the form keeps it.
  const state = writes.busy
    ? 'saving'
    : complete
      ? 'clean'
      : dirty || writes.error
        ? 'dirty'
        : 'clean'
  useEffect(() => {
    onStateChange(state)
  }, [state, onStateChange])
  const failure = writes.error ? writes.refusal(writes.error) : ''
  const code = writes.error instanceof ApiError ? writes.error.code : ''
  const nameRefused = code === 'resource-connections.name-exists'
  // The Secrets are bound one after another, so the first one without access is the refused one.
  const accessRefused = code === 'secrets.binding-name-taken'
  const form = useRef<HTMLFormElement>(null)

  const submit = () => {
    if (writes.busy || loading || obstacle || waits || !name) return
    setTried(true)
    if (Object.keys(problems).length || nameProblem || accessProblem || tooMany || nothing) {
      if (nameProblem || accessProblem) setMoreOpen(true)
      requestAnimationFrame(() =>
        form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      )
      return
    }
    writes.connect(
      {
        resource: { type, id, name },
        endpointId: isSecret ? null : endpointId,
        connectionName,
        secrets: accesses,
        before: edit?.before ?? before,
        rows: filled,
      },
      (released) =>
        onDone(
          released
            ? `${name} is connected, and ${started}.`
            : `${name} is connected to ${source.name}.`,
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
  const copies = offers
    .filter((offer) => offer.source.from === 'network')
    .map((offer) => offer.label)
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
            : `${name} belongs to another resource. Connect that resource, and the ${source.noun} gets this secret with it.`}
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
            {source.name} reads these names. Change them if the application expects others. An empty
            field adds no variable.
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
                  writes.clearError()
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
          {source.copies && copies.length > 0 && (
            <p className="field__hint">
              vPole copies {list.format(copies)} into the variables. If{' '}
              {copies.length === 1 ? 'it changes' : 'they change'} later, change them in
              Configuration.
              {Boolean(connection?.copied?.length) &&
                ` ${list.format(connection!.copied!)} ${connection!.copied!.length === 1 ? 'has' : 'have'} the host already.`}
            </p>
          )}
          {missingPassword && (
            <p className="field__hint">
              Your access does not allow sharing the password of {name}. An admin of the group can
              add it here.
            </p>
          )}
          {elsewhere && (
            <p className="field__hint">
              The password of {name} works only inside its own group and isolation scope, so the{' '}
              {source.noun} gets the address alone.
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
                {source.name} can reach {name} on port {endpoint.port}
              </dd>
            </div>
          )}
          {newSecrets.length > 0 && (
            <div>
              <dt>{isSecret ? 'Secret' : 'Password'}</dt>
              <dd>
                {source.name} can read {isSecret ? name : `the password of ${name}`}
              </dd>
            </div>
          )}
          {changesVariables && !releases && (
            <div>
              <dt>Variables</dt>
              <dd>The newest release has them already</dd>
            </div>
          )}
          {releases && (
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
                <dd>{rollout}</dd>
              </div>
            </>
          )}
          {nothing && (
            <div>
              <dt>{complete ? 'Nothing more' : 'Nothing yet'}</dt>
              <dd>
                {complete
                  ? 'Everything in this form is saved already.'
                  : 'Name a variable to use this resource.'}
              </dd>
            </div>
          )}
        </dl>
        {obstacle === 'broken' ? (
          <>
            {gone.length > 0 && (
              <Notice tone="warning">
                {gone.map((variable) => variable.name).join(', ')}{' '}
                {gone.length === 1 ? 'names' : 'name'} something that is not there any more, and
                vPole refuses to change the {source.noun} until{' '}
                {gone.length === 1 ? 'it is' : 'they are'} removed.{' '}
                <a href={listHref}>Remove {gone.length === 1 ? 'it' : 'them'} first</a>
              </Notice>
            )}
            {suspended.length > 0 && (
              <Notice tone="warning">
                {suspended.map((variable) => variable.name).join(', ')}{' '}
                {suspended.length === 1 ? 'uses' : 'use'} a suspended connection. vPole refuses to
                change the {source.noun} until its resource is restored, or until{' '}
                {suspended.length === 1 ? 'the variable is' : 'the variables are'} removed.{' '}
                <a href={listHref}>Show the connections</a>
              </Notice>
            )}
          </>
        ) : (
          obstacle && <Notice tone="warning">{obstacle}</Notice>
        )}
        {waits && !obstacle && <Notice>{waits}</Notice>}
        {tooMany && <Notice tone="error">{tooMany}</Notice>}
        {complete && (
          <Notice>
            {name} is connected to {source.name}, although the answer was lost.{' '}
            <a href={listHref}>Show the connections</a>
          </Notice>
        )}
        {failure && !complete && (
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
            disabled={writes.busy || Boolean(obstacle ?? waits) || nothing}
          >
            {writes.busy
              ? 'Connecting…'
              : connection && !opensNetwork && !newSecrets.length
                ? saveLabel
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
