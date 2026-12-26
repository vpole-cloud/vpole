// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ChoiceCards } from '../../ui/ChoiceCards'
import { Field } from '../../ui/components'
import { intervalText } from './texts'
import type { PrunePolicy, SourceSettings } from './types'

const policies: { value: PrunePolicy; title: string; description: string; detail: string }[] = [
  {
    value: 'Retain',
    title: 'Keep the resource',
    description: 'It runs on, and Git still manages it. You remove it later with a plan.',
    detail: 'Retain',
  },
  {
    value: 'Prune',
    title: 'Remove the resource',
    description: 'vPole deletes it. A resource that holds data still needs your approval.',
    detail: 'Prune',
  },
]

/** How a source follows its branch; the same on the creation page and in the settings. */
export function SyncFields({
  value,
  onChange,
}: {
  value: SourceSettings
  onChange: (value: SourceSettings) => void
}) {
  const { pollIntervalSeconds: seconds, prune } = value
  const valid = Number.isInteger(seconds) && seconds >= 60 && seconds <= 86400
  return (
    <>
      <h3 className="gitops-policy">When a manifest disappears from the branch</h3>
      <ChoiceCards
        label="When a manifest disappears from the branch"
        choices={policies}
        value={prune}
        onChange={(next) => onChange({ ...value, prune: next })}
      />
      <Field
        label="Check interval in seconds"
        hint={
          valid
            ? `vPole also reads the branch ${intervalText(seconds)}, in case GitHub did not report a push.`
            : 'From 60 (a minute) to 86400 (a day).'
        }
      >
        <input
          className="field__control"
          type="number"
          required
          min={60}
          max={86400}
          value={seconds || ''}
          onChange={(event) =>
            onChange({ ...value, pollIntervalSeconds: event.target.valueAsNumber || 0 })
          }
        />
      </Field>
    </>
  )
}
