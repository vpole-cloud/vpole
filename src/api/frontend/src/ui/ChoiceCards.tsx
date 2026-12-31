// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId } from 'react'

export interface Choice<T extends string> {
  value: T
  title: string
  description: string
  /** What the choice comes down to, such as "3 instances". */
  detail?: string
}

/** One choice of a few that need an explanation. The caller names the group with `label`. */
export function ChoiceCards<T extends string>({
  label,
  choices,
  value,
  onChange,
}: {
  label: string
  choices: readonly Choice<T>[]
  /** Empty while the reader has not chosen. */
  value: T | ''
  onChange: (value: T) => void
}) {
  const id = useId()
  return (
    <div className="choice-cards" role="radiogroup" aria-label={label}>
      {choices.map((choice) => (
        <label
          key={choice.value}
          className={`choice-card${choice.value === value ? ' is-selected' : ''}`}
        >
          <input
            type="radio"
            name={id}
            value={choice.value}
            checked={choice.value === value}
            onChange={() => onChange(choice.value)}
            aria-labelledby={`${id}-${choice.value}`}
            aria-describedby={`${id}-${choice.value}-description`}
          />
          <span className="choice-card__text">
            <strong id={`${id}-${choice.value}`}>{choice.title}</strong>
            <span className="field__hint" id={`${id}-${choice.value}-description`}>
              {choice.description}
            </span>
          </span>
          {choice.detail && <span className="field__hint">{choice.detail}</span>}
        </label>
      ))}
    </div>
  )
}
