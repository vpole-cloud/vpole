// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { Notice } from '../../ui/components'
import {
  blockedPlanNextStep,
  blockedPlanSentence,
  blockerTexts,
  isError,
  type BlockedPlanContext,
} from './blockedPlan'
import { safeCode } from './model'
import { kindLabel } from './resourceKinds'
import type { BlockedPlanReason, PlanBlocker } from './types'

/** Why vPole refused a plan, what blocks it and what to do next. */
export function BlockedPlanMessage({
  reason,
  context,
}: {
  reason: BlockedPlanReason
  context: BlockedPlanContext
}) {
  const { resourceTypes } = useAppServices()
  const { blockers, omittedBlockerCount, hiddenBlockerCount } = reason
  const nextStep = blockedPlanNextStep(reason.code, context, blockers)
  const named = (item: { kind: string; name: string }) => (
    <>
      {kindLabel(item.kind, resourceTypes)} <strong>{item.name}</strong>
    </>
  )
  return (
    <Notice
      tone={isError(reason.code) ? 'error' : 'info'}
      // The reason of a stored run is not news, so opening its page does not announce it.
      announce={context === 'preview'}
    >
      <p>
        {fill(blockedPlanSentence(reason), {
          '{resource}': reason.resource && named(reason.resource),
          '{missing}': reason.missingReference && named(reason.missingReference),
        })}{' '}
        <code>{safeCode(reason.code)}</code>
      </p>
      {blockers.length > 0 && (
        <ul className="gitops-blockers" aria-label="Resources that block the plan">
          {blockers.map((blocker) => (
            <li key={`${blocker.resource.kind}/${blocker.resource.resourceId}`}>
              <Blocker blocker={blocker} required={!reason.resource && named(blocker.required)} />
            </li>
          ))}
          {omittedBlockerCount > 0 && <li>and {omittedBlockerCount} more</li>}
          {hiddenBlockerCount > 0 && <li>and {hiddenBlockerCount} more that you cannot see</li>}
        </ul>
      )}
      {nextStep && <p>{nextStep}</p>}
    </Notice>
  )
}

function Blocker({ blocker, required }: { blocker: PlanBlocker; required: ReactNode }) {
  const { navigation, resourceTypes } = useAppServices()
  const { resource, page, sourceId } = blocker
  const { state, step } = blockerTexts(blocker)
  const registered = (type: string) => resourceTypes.some((item) => item.id === type)
  return (
    <>
      {kindLabel(resource.kind, resourceTypes)}{' '}
      {page && registered(page.resourceTypeId) ? (
        <a href={navigation.resourceHref(page)}>{resource.name}</a>
      ) : (
        <strong>{resource.name}</strong>
      )}
      , {state}.{required && <> It uses {required}.</>} {step}
      {sourceId && registered(gitOpsSourceResourceType) && (
        <>
          {' '}
          <a
            href={navigation.resourceHref({
              resourceTypeId: gitOpsSourceResourceType,
              resourceId: sourceId,
            })}
          >
            Open that source
          </a>
        </>
      )}
    </>
  )
}

/** Puts the names into a sentence. A name that the server left out becomes neutral words. */
function fill(sentence: string, names: Record<'{resource}' | '{missing}', ReactNode>) {
  return sentence.split(/(\{resource\}|\{missing\})/).map((part, index, parts) => {
    const first = index === 1 && parts[0] === ''
    if (part === '{resource}')
      return (
        <span key={index}>
          {names[part] || (first ? 'A resource of this source' : 'a resource of this source')}
        </span>
      )
    if (part === '{missing}') return <span key={index}>{names[part] || 'another resource'}</span>
    return part
  })
}
