// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useReducer } from 'react'
import {
  createSourceBuildConfiguration,
  createWebService,
  fetchSourceBuildConfigurations,
  fetchSourceBuildJobs,
  fetchWebServices,
  startSourceBuild,
} from '../../api'
import { invalidateWebServiceState } from './invalidate'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import {
  creationCommand,
  creationReducer,
  type AcceptedCreation,
  type CreationCommand,
  type CreationPhase,
  type SourceBuildCreation,
} from './creationWorkflow'
import type { NewWebService } from './api'
import type { CreationMode } from './newService'
import { connectRepository } from './repositoryChoice'
import { inAnyGroup } from '../../shell/permissions'
import { sourceBuildPermissions, webServicePermissions } from './permissions'

export function useWebServiceCreation(onCompleted: (id: string, mode: CreationMode) => void) {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  const [state, dispatch] = useReducer(creationReducer, { kind: 'editing' })
  // The create view mounts only with the write permission in some group. Once submitted, losing what
  // the command needs in its group fences the workflow; until then `execute` checks the chosen group.
  const canCreate = (command: CreationCommand) => {
    const inGroup = { resourceGroupId: command.resourceGroupId }
    // Git creation is a compound action: the service, its build configuration and the first build.
    return (
      tenant.can(webServicePermissions.write, inGroup) &&
      (command.mode !== 'git' || tenant.can(sourceBuildPermissions.write, inGroup))
    )
  }
  const permitted =
    'command' in state
      ? canCreate(state.command)
      : tenant.can(webServicePermissions.write, inAnyGroup)
  const mutation = useScopedMutation(`${scope.identity}:${permitted}`)
  const busy = mutation.busy
  const error =
    state.kind === 'editing' || state.kind === 'recoverable-failure' ? state.error : null
  const accepted = 'accepted' in state ? state.accepted : {}

  const execute = async (command: CreationCommand, prior: AcceptedCreation, recover: boolean) => {
    if (!canCreate(command)) throw new Error('Your access does not allow creating this service.')
    let phase: CreationPhase = prior.serviceId ? 'configuring' : 'connecting'
    const accepted: AcceptedCreation = { ...prior }
    return mutation.run(async (signal) => {
      const guard = () => {
        if (signal.aborted || !scope.isCurrent()) throw new DOMException('Aborted', 'AbortError')
      }
      try {
        guard()
        if (!accepted.serviceId) {
          dispatch({ type: 'begin', command })
          if (command.mode === 'git' && !recover) {
            // Everything that can be refused later is checked before something exists.
            const configurations = await fetchSourceBuildConfigurations(
              api.baseUrl,
              scope.credential(),
              api.tenantId,
              signal,
            )
            guard()
            if (configurations.some((item) => item.technicalName === command.source.technicalName))
              throw new Error(
                `Another build configuration is called ${command.source.technicalName}. Change its name under More settings.`,
              )
            accepted.sourceRepositoryId = await connectRepository(
              api,
              scope,
              command.source.repository,
              signal,
            )
          }
          phase = 'creating'
          if (recover) {
            // The create endpoint has no idempotency key. Never repeat an uncertain create.
            const page = await fetchWebServices(
              api.baseUrl,
              scope.credential(),
              api.tenantId,
              signal,
              { pageNumber: 1, pageSize: 100, search: command.input.name },
            )
            guard()
            const candidate = page.items.find(
              (item) =>
                item.name === command.input.name &&
                item.resourceGroupId === command.resourceGroupId,
            )
            throw new Error(
              candidate
                ? 'A matching service exists. Open it from the list to confirm its configuration before continuing source setup; this creation request will not be repeated.'
                : 'The creation result is still unknown. Look at the list before creating another service; this request will not be repeated.',
            )
          } else {
            const created = await createWebService(
              api.baseUrl,
              command.input,
              scope.credential(),
              api.tenantId,
            )
            guard()
            accepted.serviceId = created.id
          }
        }
        guard()
        const serviceId = accepted.serviceId
        if (command.mode === 'git') {
          phase = 'configuring'
          dispatch({ type: 'created', command, accepted: { ...accepted, serviceId } })
          // Read before every resumed write: a response can be lost after server acceptance.
          const configurations = await fetchSourceBuildConfigurations(
            api.baseUrl,
            scope.credential(),
            api.tenantId,
            signal,
          )
          guard()
          const sourceRepositoryId = accepted.sourceRepositoryId!
          const existing = configurations.find((item) => item.webServiceId === serviceId)
          if (
            existing &&
            (existing.sourceRepositoryId !== sourceRepositoryId ||
              existing.technicalName !== command.source.technicalName ||
              existing.recipe.dockerfile !== command.source.dockerfile)
          )
            throw new Error(
              'This service already has a different build configuration. Open its Configuration to look at its repository and Dockerfile.',
            )
          accepted.configurationId = existing?.id ?? accepted.configurationId
          if (!accepted.configurationId) {
            const configuration = await createSourceBuildConfiguration(
              api.baseUrl,
              {
                technicalName: command.source.technicalName,
                sourceRepositoryId,
                webServiceId: serviceId,
                recipe: { dockerfile: command.source.dockerfile },
              },
              scope.credential(),
              api.tenantId,
            )
            guard()
            accepted.configurationId = configuration.id
          }
          guard()
          phase = 'queueing'
          const configurationId = accepted.configurationId
          dispatch({
            type: 'configured',
            command,
            accepted: { ...accepted, serviceId, configurationId },
          })
          const jobs = await fetchSourceBuildJobs(
            api.baseUrl,
            serviceId,
            scope.credential(),
            api.tenantId,
            signal,
          )
          guard()
          accepted.jobId =
            jobs.items.find((job) => job.configurationId === configurationId)?.id ?? accepted.jobId
          if (!accepted.jobId) {
            const job = await startSourceBuild(
              api.baseUrl,
              configurationId,
              scope.credential(),
              api.tenantId,
            )
            guard()
            accepted.jobId = job.id
          }
        }
        await invalidateWebServiceState(scope, [['git', 'sources']])
        guard()
        dispatch({ type: 'completed', command, accepted: { ...accepted, serviceId } })
        onCompleted(serviceId, command.mode)
      } catch (error) {
        guard()
        dispatch({
          type: 'failed',
          command,
          phase,
          accepted,
          error,
          // A refusal to look for the service says nothing about the creation.
          rejected:
            !recover && error instanceof ApiError && error.status >= 400 && error.status < 500,
        })
        throw error
      }
    })
  }
  return {
    state,
    busy,
    error,
    accepted,
    locked: state.kind !== 'editing',
    /**
     * The creation stopped before its end, with a failure or without one: a change of the access cancels
     * the work of this page, and then nobody knows how far the server came.
     */
    stopped: !busy && 'command' in state && state.kind !== 'completed',
    /** Whether the reader may still do what the creation needs. */
    permitted,
    /** The name of the service in the request that was sent. */
    name: 'command' in state ? state.command.input.name : '',
    submit: (
      input: NewWebService,
      resourceGroupId: string,
      mode: CreationMode,
      source?: SourceBuildCreation,
    ) => execute(creationCommand(input, resourceGroupId, mode, source), {}, false),
    retry: () =>
      'command' in state && state.kind !== 'completed'
        ? execute(state.command, accepted, true)
        : Promise.resolve(),
  }
}
