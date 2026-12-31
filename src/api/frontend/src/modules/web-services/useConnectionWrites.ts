// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchWebService, updateWebService } from '../../api'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import {
  accessRefusal,
  closeAccess,
  openAccess,
  readBindings,
  readNetworks,
  VariablesChanged,
  type CommandScope,
  type ConnectCommand,
  type ConnectStep,
} from '../connections/commands'
import { rowsOf, sameVariables, type BoundVariable } from '../connections/model'
import { rowProblems, serviceConnections, sourceOf, withVariables } from './connections'
import { invalidateWebServiceState } from './invalidate'
import type { WebService } from './types'
import { useWebServiceMutation } from './useWebServiceMutation'

const noNames = new Map<string, string | null>()

/** What a change of the service answered, in the words of the page. */
const refusals: Record<string, string> = {
  'web-services.revision-changed': 'The service was changed at the same moment. Try again.',
  'web-services.update.concurrent-change': 'The service was changed at the same moment. Try again.',
}
const missingParts: Record<string, string> = {
  ConnectionUnavailable: 'a variable names a connection that is suspended or no longer exists',
  EndpointFieldUnavailable: 'a resource no longer offers a value that a variable uses',
  EndpointChanged: 'the address of a resource changes at the moment',
  SecretBindingUnavailable: 'a variable names a secret that the service may not use',
  SecretConsumerUnavailable: 'the service does not run where the secret is available',
  SecretValuesMissing: 'a secret has no value for a key that a variable uses',
  SecretKeyUnavailable: 'a secret no longer has a key that a variable uses',
}
export function connectionRefusal(error: unknown) {
  if (error instanceof ApiError) {
    const access = accessRefusal(error.code, { noun: 'service' })
    if (access) return access
    if (error.code && Object.hasOwn(refusals, error.code)) return refusals[error.code]
    if (error.code === 'web-services.dependency-unavailable') {
      const reason = String(error.problem?.reasonCode ?? '')
      return `Refused, because ${missingParts[reason] ?? 'something that a variable uses is not available'}.`
    }
  }
  return error instanceof Error ? error.message : ''
}

/** The commands behind one connection of a service, with the step that only a service has: its variables. */
export function useConnectionWrites(
  service: WebService,
  { allowed, seesAll }: { allowed: boolean; seesAll: boolean },
  onChanged: () => Promise<unknown>,
) {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  const { credential, isCurrent } = scope
  const mutation = useWebServiceMutation(`connections:${service.id}`, allowed)
  const [done, setDone] = useState<readonly ConnectStep[]>([])
  const { id } = service
  const readService = (signal: AbortSignal) =>
    fetchWebService(api.baseUrl, id, credential(), api.tenantId, signal)
  const commandScope = (signal: AbortSignal): CommandScope => ({
    base: api.baseUrl,
    tenantId: api.tenantId,
    credential,
    signal,
    source: sourceOf(service),
  })
  const step = (next: ConnectStep) => setDone((steps) => [...steps, next])
  const save = (current: WebService, config: WebService['spec']['config'], signal: AbortSignal) =>
    updateWebService(
      api.baseUrl,
      current,
      { spec: { ...current.spec, config } },
      credential(),
      api.tenantId,
      signal,
    )
  const refresh = async () => {
    await onChanged()
    await invalidateWebServiceState(scope, [['connections'], ['secrets']])
  }
  /** Some steps can be done although a later one failed. */
  const run = <T>(action: (signal: AbortSignal) => Promise<T>, accepted: (value: T) => void) =>
    mutation
      .run(action, async (value, guard) => {
        await refresh()
        guard()
        accepted(value)
      })
      .catch(() => {
        if (isCurrent()) void refresh()
      })

  const connect = (command: ConnectCommand, accepted: (released: boolean) => void) => {
    setDone([])
    const { resource, before, rows } = command
    return run(async (signal) => {
      const { networks, secrets, created } = await openAccess(commandScope(signal), command, step)
      const current = await readService(signal)
      const saved = rowsOf(
        serviceConnections(current, {
          networks,
          secrets,
          names: noNames,
          seesAll,
        }).connections.find((item) => item.id === resource.id)?.variables ?? [],
      )
      if (sameVariables(saved, rows)) return false
      if (!sameVariables(saved, before))
        throw new VariablesChanged(
          'Somebody changed the variables of this connection in the meantime. The current ones are shown now.',
        )
      const own = saved.map(({ name }) => name)
      const [problem] = Object.entries(rowProblems(current, rows, new Set(own)))
      if (problem)
        throw new Error(`${rows.find((row) => row.id === problem[0])?.name}: ${problem[1]}`)
      const connectionTo = (endpoint: string) => {
        const network = networks.find(
          (item) =>
            item.destinationResourceId === resource.id &&
            item.endpointId === endpoint &&
            item.status !== 'Deleting',
        )
        const known = network ?? created
        if (!known) throw new Error('The connection was removed in the meantime. Try again.')
        return known
      }
      const secretNames = new Map(
        [...command.secrets, ...secrets.map(({ secret }) => secret)].map((item) => [
          item.id,
          item.name,
        ]),
      )
      const secretName = (secretId: string) => {
        const known = secretNames.get(secretId)
        if (!known) throw new Error('The secret was removed in the meantime. Try again.')
        return known
      }
      const names = { connection: connectionTo, secret: secretName }
      await save(current, withVariables(current.spec.config, own, rows, names), signal)
      return true
    }, accepted)
  }

  /** Saves the service without variables that name something which is not there. */
  const forget = (variables: readonly BoundVariable[], accepted: () => void) => {
    setDone([])
    return run(async (signal) => {
      const current = await readService(signal)
      const { connectionEnvironmentReferences, secretEnvironmentReferences } = current.spec.config
      // Only those that still name the same thing: somebody can have given a name to something else.
      const left = variables.filter(
        ({ name, referenceId }) =>
          connectionEnvironmentReferences?.[name]?.connectionId === referenceId ||
          secretEnvironmentReferences?.[name]?.secretId === referenceId,
      )
      if (left.length) await save(current, without(current, left), signal)
    }, accepted)
  }

  /**
   * First the variables, because the next deployment would fail with them, and then the access.
   * `keepVariables` is for a service that the reader or the console may not change.
   */
  const disconnect = (
    parts: {
      networkIds: readonly string[]
      secretIds: readonly string[]
      /** The variables that the reader agreed to remove. */
      variables: readonly string[]
    },
    keepVariables: boolean,
    accepted: () => void,
  ) => {
    setDone([])
    return run(async (signal) => {
      const commands = commandScope(signal)
      const [networks, secrets] = await Promise.all([
        readNetworks(commands),
        readBindings(commands),
      ])
      if (!keepVariables) {
        const current = await readService(signal)
        const { connections, broken } = serviceConnections(current, {
          networks,
          secrets,
          names: noNames,
          seesAll,
        })
        const removed = new Set([...parts.networkIds, ...parts.secretIds])
        const own = [...connections.flatMap((item) => item.variables), ...broken].filter(
          ({ referenceId }) => removed.has(referenceId),
        )
        // The service is saved only for variables of this connection, and then no broken one may stay.
        const variables = own.length
          ? [...own, ...broken.filter((variable) => !own.includes(variable))]
          : []
        if (variables.some(({ name }) => !parts.variables.includes(name)))
          throw new VariablesChanged(
            'Somebody changed the variables of the service in the meantime. The question names the current ones now.',
          )
        if (variables.length) {
          await save(current, without(current, variables), signal)
          step('variables')
        }
      }
      await closeAccess(commands, { networks, secrets }, parts, step)
    }, accepted)
  }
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

const without = ({ spec: { config } }: WebService, variables: readonly BoundVariable[]) => {
  const removed = new Set(variables.map(({ name }) => name))
  const rest = <T>(references: Record<string, T> = {}): Record<string, T> =>
    Object.fromEntries(Object.entries(references).filter(([name]) => !removed.has(name)))
  return {
    ...config,
    connectionEnvironmentReferences: rest(config.connectionEnvironmentReferences),
    secretEnvironmentReferences: rest(config.secretEnvironmentReferences),
  }
}
