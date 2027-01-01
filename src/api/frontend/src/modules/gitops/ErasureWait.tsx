// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Notice } from '../../ui/components'
import { momentText, periodText } from '../../ui/deletion/deletionTexts'
import { erasuresToWaitFor } from './previewModel'
import { kindLabel } from './resourceKinds'
import type { PreviewAction } from './types'

/** Which old resources stop the rest of a plan, until when, and how a person ends the wait. */
export function ErasureWait({ actions }: { actions: readonly PreviewAction[] }) {
  const { resourceTypes } = useAppServices()
  const waits = erasuresToWaitFor(actions)
  if (waits.length === 0) return null
  return (
    <Notice tone="warning">
      <p>
        This plan removes the old resources first. It creates and changes nothing before the data of
        these resources is erased:
      </p>
      <ul>
        {waits.map(({ id, resource, erasure }) => (
          <li key={id}>
            {kindLabel(resource.kind, resourceTypes)} <strong>{resource.name}</strong>,{' '}
            {erasure.atUtc
              ? `on ${momentText(erasure.atUtc)}`
              : `${periodText(erasure.afterSeconds)} after its deletion starts`}
          </li>
        ))}
      </ul>
      <p>
        To go on sooner, open the deleted resource and choose “Erase now”. This needs the permission
        to delete it.
      </p>
    </Notice>
  )
}
