// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import type { Requirement } from '../data/requirements'
import { resourceGroupPermissions } from '../modules/resource-groups/permissions'
import { useAppServices } from '../shell/AppContext'

export type RequirementName = 'group' | 'isolation' | 'target' | 'storage' | 'compute'

const plurals: Record<RequirementName, string> = {
  group: 'Resource groups',
  isolation: 'Isolation scopes',
  target: 'Deployment targets',
  storage: 'Storage profiles',
  compute: 'Compute profiles',
}
const singulars: Record<RequirementName, string> = {
  group: 'resource group',
  isolation: 'isolation scope',
  target: 'deployment target',
  storage: 'storage profile',
  compute: 'compute profile',
}

/** Errors from the server often come without a final period. */
const sentence = (text: string) => (!text || /[.!?]$/.test(text) ? text : `${text}.`)

/** The state of a choice at its field: `missing` says what is missing and who can add it. */
export function RequirementMessage({
  state,
  plural,
  singular,
  missing,
}: {
  state: Requirement
  plural: string
  singular: string
  missing: ReactNode
}) {
  switch (state.kind) {
    case 'failed':
      return (
        <span className="field-error">
          {plural} could not be loaded. {sentence(state.error)} Use “Refresh choices” to try again.
        </span>
      )
    case 'gone':
      return (
        <span className="field-error">
          The selected {singular} is no longer available. Select another one.
        </span>
      )
    case 'missing':
      return <span className="field-missing">{missing}</span>
    case 'ready':
    case 'waiting':
    case 'loading':
      return null
  }
}

/**
 * Says at the field of a create form why nothing can be selected there, and who can change that. All
 * forms that use `useResourceChoices` share it. Pass it to `Field` as `note`.
 */
export function RequirementNote({
  name,
  state,
  /** What the form creates, such as "PostgreSQL". */
  resource,
  target = 'the selected deployment target',
  groupsWithoutPermission = false,
}: {
  name: RequirementName
  state: Requirement
  resource: string
  target?: string
  groupsWithoutPermission?: boolean
}) {
  const { auth, navigation, tenant } = useAppServices()
  const missing = () => {
    switch (name) {
      case 'group':
        if (groupsWithoutPermission)
          return `Your access does not allow creating ${resource} in any resource group. A tenant administrator can change it.`
        return tenant.can(resourceGroupPermissions.write) ? (
          <>
            This tenant has no resource group yet.{' '}
            <a
              href={navigation.resourceHref({
                resourceTypeId: 'pole/resource-group',
                resourceId: 'create',
              })}
            >
              Create a resource group
            </a>
          </>
        ) : (
          'This tenant has no resource group yet. A tenant administrator can create one.'
        )
      case 'isolation':
        return 'This resource group has no active isolation scope. A tenant administrator can add one.'
      case 'target':
        return 'No deployment target is available. A platform administrator can add or enable one.'
      case 'storage':
      case 'compute':
        return (
          <>
            {missingProfile(singulars[name], state, resource, target)}
            {/* Compute profiles have no page yet. */}
            {name === 'storage' && auth.isPlatformAdmin && (
              <>
                {' '}
                <a href={navigation.href('storage')}>Open storage profiles</a>
              </>
            )}
          </>
        )
    }
  }
  return (
    <RequirementMessage
      state={state}
      plural={plurals[name]}
      singular={singulars[name]}
      missing={state.kind === 'missing' && missing()}
    />
  )
}

function missingProfile(profile: string, state: Requirement, resource: string, target: string) {
  const elsewhere = state.kind === 'missing' ? state.elsewhere : undefined
  if (elsewhere?.length)
    return `No ${profile} for ${resource} fits ${target}. Select ${elsewhere.join(' or ')}, which has one, or ask a platform administrator to add one for ${target}.`
  return elsewhere
    ? `No ${profile} is available for ${resource}. A platform administrator can add one.`
    : `No ${profile} for ${resource} is available on ${target}. A platform administrator can add one.`
}

/** The first option of a select: it says why there is nothing else to choose. */
export function RequirementPlaceholder({
  state,
  choose,
  waiting = 'Select a target first',
}: {
  state: Requirement
  choose: string
  waiting?: string
}) {
  const text =
    state.kind === 'loading'
      ? 'Loading choices…'
      : state.kind === 'waiting'
        ? waiting
        : state.kind === 'failed'
          ? 'Could not be loaded'
          : state.kind === 'missing'
            ? 'None available'
            : choose
  return <option value="">{text}</option>
}

/** Names, next to the submit button, the fields whose notes explain why the form cannot be sent. */
export function MissingRequirements({ fields }: { fields: [label: string, state: Requirement][] }) {
  const named = fields.filter(([, { kind }]) => kind === 'missing' || kind === 'failed')
  // The live region stays mounted, so assistive technology announces a requirement that appears later.
  return (
    <p className="field__hint" role="status">
      {named.length > 0 && `Not possible yet. See: ${named.map(([label]) => label).join(', ')}.`}
    </p>
  )
}
