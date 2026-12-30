// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import {
  closeAccess,
  openAccess,
  readBindings,
  readNetworks,
  VariablesChanged,
  type CommandScope,
  type ConnectCommand,
  type ConnectStep,
} from '../connections/commands'
import {
  rowsOf,
  sameVariables,
  type BoundVariable,
  type ConnectionReads,
  type ConnectionSource,
} from '../connections/model'
import { fetchResourceEndpoints } from '../operations/api'
import { fetchFunction, fetchFunctionReleases, updateFunction } from './api'
import {
  droppedVariables,
  functionConnections,
  hasConfiguration,
  newestRelease,
  readsSecret,
  rowProblems,
  secretUse,
  specWith,
  withoutVariables,
  withVariables,
} from './functionConnections'
import type { FunctionApp, FunctionRelease, FunctionSpec } from './types'

const noNames = new Map<string, string | null>()

/** A save cannot keep a variable of a Secret that is gone, so the reader has to agree to lose it first. */
function requireNoDropped(newest: FunctionRelease, agreed: readonly string[]) {
  const dropped = droppedVariables(newest, agreed)
  if (dropped.length)
    throw new Error(
      `The secret of ${dropped.join(', ')} is gone, so no variable was saved. Remove ${dropped.length === 1 ? 'that variable' : 'those variables'} first.`,
    )
}

/** What a disconnection removes. */
export interface DisconnectParts {
  networkIds: readonly string[]
  secretIds: readonly string[]
  /** The variables that the reader agreed to remove. */
  variables: readonly string[]
}

/** The commands behind one connection of a function. A change of its variables is a new release. */
export function useFunctionConnectionWrites(
  source: ConnectionSource,
  allowed: boolean,
  onChanged: () => Promise<unknown>,
) {
  const { api } = useAppServices()
  const { credential, identity, invalidate, isCurrent } = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${identity}:${source.id}:connections:${allowed}`)
  const [done, setDone] = useState<readonly ConnectStep[]>([])
  const step = (next: ConnectStep) => setDone((steps) => [...steps, next])
  const commandScope = (signal: AbortSignal): CommandScope => ({
    base: api.baseUrl,
    tenantId: api.tenantId,
    credential,
    signal,
    source,
  })
  /** The function first: a release that comes after it is not the one that a save replaces. */
  const readFunction = async (signal: AbortSignal) => {
    const { functionApp, activeRevision } = await fetchFunction(
      api.baseUrl,
      source.id,
      credential(),
      api.tenantId,
      signal,
    )
    const releases = await fetchFunctionReleases(
      api.baseUrl,
      source.id,
      credential(),
      api.tenantId,
      signal,
    )
    const newest = newestRelease(functionApp, releases)
    if (!newest) throw new Error('This function has no release yet, so it has no variables.')
    return { app: functionApp, newest, live: activeRevision }
  }
  const save = (
    { id, name, tags }: FunctionApp,
    release: FunctionRelease,
    configuration: FunctionSpec['configuration'],
    signal: AbortSignal,
  ) =>
    updateFunction(
      api.baseUrl,
      { id, name, revision: release.revisionNumber },
      { spec: specWith(release, configuration), tags },
      credential(),
      api.tenantId,
      signal,
    )
  const connectionsOf = (
    release: FunctionRelease,
    reads: Pick<ConnectionReads, 'networks' | 'secrets'>,
  ) => functionConnections(release, { ...reads, names: noNames, seesAll: true })
  const refresh = async () => {
    await onChanged()
    await invalidate([['connections'], ['secrets']])
  }
  /** Some steps can be done although a later one failed. */
  const run = <T>(
    action: (signal: AbortSignal) => Promise<T>,
    accepted: (value: T) => void,
    failed?: (error: unknown) => void,
  ) => {
    setDone([])
    return mutation
      .run(action, async (value) => {
        await refresh()
        if (isCurrent()) accepted(value)
      })
      .catch((error: unknown) => {
        if (!isCurrent()) return
        void refresh()
        failed?.(error)
      })
  }

  const connect = (command: ConnectCommand, accepted: (released: boolean) => void) =>
    void run(async (signal) => {
      const { resource, before, rows } = command
      const scope = commandScope(signal)
      const { networks, secrets, created } = await openAccess(scope, command, step)
      const { app, newest } = await readFunction(signal)
      const saved = rowsOf(
        connectionsOf(newest, { networks, secrets }).connections.find(
          ({ id }) => id === resource.id,
        )?.variables ?? [],
      )
      if (sameVariables(before, rows) && sameVariables(saved, before)) return false
      const copies = rows.flatMap((row) => (row.source.from === 'network' ? [row.source] : []))
      // The answer of a new connection has no address yet.
      const known = created && copies.length ? await readNetworks(scope) : networks
      const values = copies.some(({ value }) => value === 'Configuration')
        ? await fetchResourceEndpoints(
            api.baseUrl,
            resource.type,
            resource.id,
            credential(),
            api.tenantId,
            signal,
            { resourceType: source.type, resourceId: source.id },
          )
        : undefined
      const secretNames = new Map(
        [...command.secrets, ...secrets.map(({ secret }) => secret)].map(({ id, name }) => [
          id,
          name,
        ]),
      )
      const own = saved.map(({ name }) => name)
      const copyOf = (copy: (typeof copies)[number]) => {
        const target = known
          .find(
            ({ destinationResourceId, endpointId, status }) =>
              destinationResourceId === resource.id &&
              endpointId === copy.endpointId &&
              status !== 'Deleting',
          )
          ?.targets.find(({ phase }) => phase === 'Apply')
        const value =
          copy.value === 'Configuration'
            ? values?.endpoints
                .find(({ id }) => id === copy.endpointId)
                ?.configuration.find(({ key }) => key === copy.key)?.value
            : copy.value === 'Host'
              ? target?.host
              : target && String(target.port)
        if (value === undefined)
          throw new Error(
            `${resource.name} does not tell its address yet, so no variable was saved. Try again in a moment.`,
          )
        return value
      }
      const wanted = withVariables(newest, own, rows, {
        copyOf,
        secretName: (secretId) => {
          const name = secretNames.get(secretId)
          if (!name) throw new Error('The secret was removed in the meantime. Try again.')
          return name
        },
      })
      // A save whose answer was lost is not sent twice.
      if (hasConfiguration(newest, wanted)) return false
      requireNoDropped(newest, own)
      if (!sameVariables(saved, before))
        throw new VariablesChanged(
          'Somebody changed the variables of this connection in the meantime. The current ones are shown now.',
        )
      const [problem] = Object.entries(
        rowProblems(newest, rows, new Set(own), (copy) =>
          copy.from === 'network' ? copyOf(copy) : undefined,
        ),
      )
      if (problem)
        throw new Error(`${rows.find(({ id }) => id === problem[0])?.name}: ${problem[1]}`)
      await save(app, newest, wanted, signal)
      return true
    }, accepted)

  /** Starts a release without variables whose Secret is not there. */
  const forget = (variables: readonly BoundVariable[], accepted: () => void) =>
    void run(async (signal) => {
      const { app, newest } = await readFunction(signal)
      const { secretReferences } = newest.spec.configuration
      // Only those that still name the same Secret: somebody can have given a name to another one.
      const left = variables
        .filter(({ name, referenceId }) => secretReferences[name]?.secretId === referenceId)
        .map(({ name }) => name)
      requireNoDropped(newest, left)
      if (left.length) await save(app, newest, withoutVariables(newest, left), signal)
    }, accepted)

  /**
   * A new release without the variables comes first, and the access goes when no release needs it: an instance that
   * starts without its Secret cannot run. `accepted` gets the number of the release that has to become live before,
   * or nothing when the access is removed.
   *
   * With `now` the access goes although the live release needs it. With `keepVariables` nobody looks at the releases;
   * it is for a function that the reader or the console may not change.
   */
  const disconnect = (
    parts: DisconnectParts,
    how: 'afterRelease' | 'now' | 'keepVariables',
    accepted: (waitsFor: number | undefined) => void,
    failed?: (error: unknown) => void,
  ) =>
    void run(
      async (signal) => {
        const scope = commandScope(signal)
        const [networks, secrets] = await Promise.all([readNetworks(scope), readBindings(scope)])
        if (how !== 'keepVariables') {
          const { app, newest, live } = await readFunction(signal)
          const { connections, broken } = connectionsOf(newest, { networks, secrets })
          const own = [...connections.flatMap((item) => item.variables), ...broken].filter(
            ({ referenceId }) => parts.secretIds.includes(referenceId),
          )
          // The function is saved only for variables of this connection, and then no broken one may stay.
          const variables = own.length
            ? [...new Set([...own, ...broken].map(({ name }) => name))]
            : []
          if (variables.some((name) => !parts.variables.includes(name)))
            throw new VariablesChanged(
              `Release ${newest.revisionNumber} reads ${own.map(({ name }) => name).join(', ')} from it, so nothing was removed.`,
            )
          if (variables.length) {
            const { revisionNumber } = await save(
              app,
              newest,
              withoutVariables(newest, variables),
              signal,
            )
            step('variables')
            if (live && readsSecret(live, parts.secretIds)) return revisionNumber
          } else if (how === 'afterRelease') {
            const use = secretUse(newest, live, parts.secretIds)
            if (use === 'starting') return newest.revisionNumber
            if (use === 'live')
              throw new Error(
                `Release ${newest.revisionNumber} failed, and release ${live!.revisionNumber} still needs the access, so nothing was removed.`,
              )
          }
        }
        await closeAccess(scope, { networks, secrets }, parts, step)
        return undefined
      },
      accepted,
      failed,
    )
  return {
    busy: mutation.busy,
    error: mutation.error,
    /** The steps that the last press did. */
    done,
    clearError: mutation.clearError,
    connect,
    disconnect,
    forget,
  }
}
