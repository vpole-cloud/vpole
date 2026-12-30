// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchWebService, updateWebService } from '../../api'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { bindSecret, fetchConsumerSecretBindings, removeSecretBinding } from '../secrets/api'
import {
  createResourceConnection,
  deleteResourceConnection,
  fetchServiceNetworks,
} from './connectionApi'
import {
  connectableKinds,
  rowProblems,
  rowsOf,
  sameVariables,
  serviceConnections,
  withVariables,
  type BoundVariable,
  type VariableRow,
} from './connections'
import { invalidateWebServiceState } from './invalidate'
import { webServiceType } from './pages'
import type { WebService } from './types'
import { useWebServiceMutation } from './useWebServiceMutation'

export interface ConnectCommand {
  resource: { type: string; id: string; name: string }
  /** The endpoint that the service has to reach, or null for a Secret. */
  endpointId: string | null
  connectionName: string
  /** The Secrets that the service has to be able to read, with the name of its access to each. */
  secrets: readonly { id: string; name: string; accessName: string }[]
  /** The variables when the form was opened. */
  before: readonly VariableRow[]
  rows: readonly VariableRow[]
}
export type ConnectStep = 'network' | 'secret' | 'variables'

/** Somebody else changed the same variables while the form was open. */
export class VariablesChanged extends Error {}

const noNames = new Map<string, string | null>()

/** What a command answered, in the words of the page. */
const refusals: Record<string, string> = {
  'resource-connections.name-exists':
    'Another connection has this name. Give this one another name under More settings.',
  'resource-connections.source-has-no-placement':
    'The service does not run yet, so it cannot connect.',
  'resource-connections.destination-has-no-placement':
    'The resource does not run yet. Try again when it does.',
  'resource-connections.deployment-deleting': 'One of the two is being deleted.',
  'resource-connections.version-changed':
    'The connection was changed at the same moment. Try again.',
  'resource-connections.deletion-conflict':
    'The connection was changed at the same moment. Try again.',
  'secrets.binding-name-taken':
    'Another access has this name. Give this one another name under More settings.',
  'secrets.version-changed': 'The secret was changed at the same moment. Try again.',
  'web-services.revision-changed': 'The service was changed at the same moment. Try again.',
  'web-services.update.concurrent-change': 'The service was changed at the same moment. Try again.',
}
const missingParts: Record<string, string> = {
  ConnectionUnavailable: 'a variable names a connection that no longer exists',
  EndpointFieldUnavailable: 'a resource no longer offers a value that a variable uses',
  EndpointChanged: 'the address of a resource changes at the moment',
  SecretBindingUnavailable: 'a variable names a secret that the service may not use',
  SecretConsumerUnavailable: 'the service does not run where the secret is available',
  SecretValuesMissing: 'a secret has no value for a key that a variable uses',
  SecretKeyUnavailable: 'a secret no longer has a key that a variable uses',
}
export function connectionRefusal(error: unknown) {
  if (error instanceof ApiError) {
    if (error.code && Object.hasOwn(refusals, error.code)) return refusals[error.code]
    if (error.code === 'web-services.dependency-unavailable') {
      const reason = String(error.problem?.reasonCode ?? '')
      return `Refused, because ${missingParts[reason] ?? 'something that a variable uses is not available'}.`
    }
  }
  return error instanceof Error ? error.message : ''
}

/**
 * The commands behind one connection. No transaction covers them, so each press reads first what exists and does
 * only the rest. That is also how a request without an answer is never sent twice.
 */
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
  const read = {
    service: (signal: AbortSignal) =>
      fetchWebService(api.baseUrl, id, credential(), api.tenantId, signal),
    networks: (signal: AbortSignal) =>
      fetchServiceNetworks(api.baseUrl, id, credential(), api.tenantId, signal),
    secrets: (signal: AbortSignal) =>
      fetchConsumerSecretBindings(
        api.baseUrl,
        { type: webServiceType, id },
        credential(),
        api.tenantId,
        signal,
      ),
  }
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
  const run = (action: (signal: AbortSignal) => Promise<unknown>, accepted: () => void) =>
    mutation
      .run(action, async (_value, guard) => {
        await refresh()
        guard()
        accepted()
      })
      .catch(() => {
        if (isCurrent()) void refresh()
      })

  const connect = (command: ConnectCommand, accepted: () => void) => {
    setDone([])
    const { resource, endpointId, connectionName, before, rows } = command
    return run(async (signal) => {
      const networks = await read.networks(signal)
      let created: { id: string; name: string } | undefined
      const toResource = networks.filter(
        ({ destinationResourceId }) => destinationResourceId === resource.id,
      )
      if (
        endpointId !== null &&
        !toResource.some((item) => item.endpointId === endpointId && item.status !== 'Deleting')
      ) {
        if (toResource.some((item) => item.endpointId === endpointId))
          throw new Error(
            `${resource.name} is still being disconnected. Try again when it has left the list.`,
          )
        const { id: connectionId } = await createResourceConnection(
          api.baseUrl,
          {
            name: connectionName,
            source: { kind: 'WebService', name: service.name },
            destination: { kind: connectableKinds[resource.type].kind, name: resource.name },
            endpoint: endpointId,
          },
          credential(),
          api.tenantId,
          signal,
        )
        created = { id: connectionId, name: connectionName }
        setDone((steps) => [...steps, 'network'])
      }
      const secrets = await read.secrets(signal)
      const absent = command.secrets.filter(
        ({ id: secretId }) => !secrets.some(({ secret }) => secret.id === secretId),
      )
      for (const { name, accessName } of absent)
        await bindSecret(
          api.baseUrl,
          name,
          {
            name: accessName,
            consumer: { kind: 'WebService', name: service.name },
            keyMappings: {},
          },
          credential(),
          api.tenantId,
          signal,
        )
      if (absent.length) setDone((steps) => [...steps, 'secret'])
      const current = await read.service(signal)
      const saved = rowsOf(
        serviceConnections(current, {
          networks,
          secrets,
          names: noNames,
          seesAll,
        }).connections.find((item) => item.id === resource.id)?.variables ?? [],
      )
      if (sameVariables(saved, rows)) return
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
    }, accepted)
  }

  /** Saves the service without variables that name something which is not there. */
  const forget = (variables: readonly BoundVariable[], accepted: () => void) => {
    setDone([])
    return run(async (signal) => {
      const current = await read.service(signal)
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
      const [networks, secrets] = await Promise.all([read.networks(signal), read.secrets(signal)])
      if (!keepVariables) {
        const current = await read.service(signal)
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
          setDone((steps) => [...steps, 'variables'])
        }
      }
      for (const { secret, binding } of secrets)
        if (parts.secretIds.includes(secret.id))
          await removeSecretBinding(
            api.baseUrl,
            secret,
            binding.name,
            credential(),
            api.tenantId,
            signal,
          )
      if (parts.secretIds.length) setDone((steps) => [...steps, 'secret'])
      for (const network of networks)
        if (parts.networkIds.includes(network.id) && network.status !== 'Deleting')
          await deleteResourceConnection(api.baseUrl, network, credential(), api.tenantId, signal)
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
