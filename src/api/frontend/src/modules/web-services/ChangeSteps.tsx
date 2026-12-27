// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ComponentType } from 'react'
import { AttentionIcon, CheckIcon, UpdatingIcon } from '../../ui/icons'
import type { Step } from './changeModel'

const icons: Partial<Record<Step['state'], ComponentType>> = {
  done: CheckIcon,
  running: UpdatingIcon,
  failed: AttentionIcon,
}

/** Build, release and rollout of one change. The words carry the state; color and icon repeat it. */
export function ChangeSteps({ steps }: { steps: readonly Step[] }) {
  return (
    <ol className="change-steps">
      {steps.map(({ name, state, detail }) => {
        const Icon = icons[state]
        return (
          <li key={name} className={`change-step change-step--${state}`}>
            {Icon ? <Icon /> : <span aria-hidden="true">–</span>}
            <span>
              <strong>{name}</strong>
              <span>{detail}</span>
            </span>
          </li>
        )
      })}
    </ol>
  )
}
