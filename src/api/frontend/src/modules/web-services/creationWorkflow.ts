// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { NewWebService } from './api'
import { isTechnicalName, type CreationMode } from './newService'
import type { RepositoryChoice } from './repositoryChoice'

export interface SourceBuildCreation {
  repository: RepositoryChoice
  /** The name of the build configuration. */
  technicalName: string
  dockerfile: string
}

export type CreationCommand = Readonly<
  {
    input: NewWebService
    /** The permissions and the inventory know the group by its ID. */
    resourceGroupId: string
  } & ({ mode: 'image' } | { mode: 'git'; source: SourceBuildCreation })
>
export interface AcceptedCreation {
  sourceRepositoryId?: string
  serviceId?: string
  configurationId?: string
  jobId?: string
}
export type CreationPhase = 'connecting' | 'creating' | 'configuring' | 'queueing'
export type CreationState =
  | { kind: 'editing'; error?: unknown }
  | { kind: 'creating'; command: CreationCommand }
  | {
      kind: 'configuring'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string }
    }
  | {
      kind: 'queueing'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string; configurationId: string }
    }
  | {
      kind: 'completed'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string }
    }
  | {
      kind: 'recoverable-failure'
      phase: CreationPhase
      command: CreationCommand
      accepted: AcceptedCreation
      error: unknown
    }
export type CreationEvent =
  | { type: 'begin'; command: CreationCommand }
  | {
      type: 'created'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string }
    }
  | {
      type: 'configured'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string; configurationId: string }
    }
  | {
      type: 'completed'
      command: CreationCommand
      accepted: AcceptedCreation & { serviceId: string }
    }
  | {
      type: 'failed'
      command: CreationCommand
      phase: CreationPhase
      accepted: AcceptedCreation
      error: unknown
      rejected?: boolean
    }

export function creationReducer(_state: CreationState, event: CreationEvent): CreationState {
  switch (event.type) {
    case 'begin':
      return { kind: 'creating', command: event.command }
    case 'created':
      return { kind: 'configuring', command: event.command, accepted: event.accepted }
    case 'configured':
      return { kind: 'queueing', command: event.command, accepted: event.accepted }
    case 'completed':
      return { kind: 'completed', command: event.command, accepted: event.accepted }
    case 'failed':
      // Before the creation nothing is left halfway: a repository that is connected already is found again.
      return (event.rejected || event.phase === 'connecting') && !event.accepted.serviceId
        ? { kind: 'editing', error: event.error }
        : {
            kind: 'recoverable-failure',
            phase: event.phase,
            command: event.command,
            accepted: event.accepted,
            error: event.error,
          }
  }
}

// This command stays local to the editor; no credential or form payload enters a shared cache.
export function creationCommand(
  input: NewWebService,
  resourceGroupId: string,
  mode: CreationMode,
  source?: SourceBuildCreation,
): CreationCommand {
  const snapshot = structuredClone(input)
  if (mode === 'git') {
    if (!source) throw new Error('Select a repository first.')
    if (!isTechnicalName(source.technicalName) || !isTechnicalName(source.repository.technicalName))
      throw new Error('Use a lowercase technical name up to 63 characters, starting with a letter.')
    if (!source.dockerfile.trim() || source.dockerfile.length > 100000)
      throw new Error('Provide an executable Dockerfile up to 100000 characters.')
    return {
      mode,
      input: snapshot,
      resourceGroupId,
      source: structuredClone(source),
    }
  }
  return { mode, input: snapshot, resourceGroupId }
}
