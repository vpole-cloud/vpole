// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRef, useState, type ReactNode } from 'react'
import { Button } from '../../ui/components'
import { EditedSetting } from '../../ui/Settings'
import { pastedVariables, readVariable, variableText } from './configurationModel'
import type { Item, VariableFields } from './configurationModel'

/** The plain variables of a function. Those from secrets are not here. */
export function VariableRows({
  items,
  problemOf,
  conflicts,
  onChange,
  onAdd,
}: {
  items: Item[]
  problemOf: (setting: string, value: string) => string | undefined
  /** The question about a variable that somebody else changed too. */
  conflicts: Record<string, ReactNode>
  onChange: (setting: string, text: string) => void
  /** Adds rows and returns the setting of the last one. */
  onAdd: (variables: VariableFields[]) => string
}) {
  const [added, setAdded] = useState<string>()
  const add = useRef<HTMLButtonElement>(null)
  return (
    <>
      {items.length > 0 && (
        <ul className="function-variables">
          {items.map(({ setting, saved, text, changed }) => {
            if (!text) {
              const { name } = readVariable(saved)
              return (
                <li key={setting}>
                  <EditedSetting changed>
                    <RemovedVariable name={name} onKeep={() => onChange(setting, saved)} />
                    {conflicts[setting]}
                  </EditedSetting>
                </li>
              )
            }
            const variable = readVariable(text)
            const called = saved ? readVariable(saved).name : variable.name.trim()
            const of = called ? ` of ${called}` : ' of the new variable'
            const problem = problemOf(setting, variable.name)
            const problemId = `problem-${setting}`
            const change = (next: Partial<VariableFields>) =>
              onChange(setting, variableText({ ...variable, ...next }))
            return (
              <li key={setting}>
                <EditedSetting changed={changed}>
                  <div className="function-variable">
                    <input
                      className="field__control"
                      aria-label={`Name${of}`}
                      placeholder="Name"
                      aria-invalid={Boolean(problem)}
                      aria-describedby={problem ? problemId : undefined}
                      autoComplete="off"
                      spellCheck={false}
                      autoFocus={setting === added}
                      value={variable.name}
                      onChange={({ target }) => change({ name: target.value })}
                      onPaste={(event) => {
                        // Lines like NAME=value become rows, but only where nothing is typed yet.
                        if (variable.name || variable.value) return
                        const pasted = pastedVariables(event.clipboardData.getData('text'))
                        if (!pasted) return
                        event.preventDefault()
                        const [first, ...others] = pasted
                        change(first)
                        if (others.length) setAdded(onAdd(others))
                      }}
                    />
                    {/* Not an input: a value can have several lines, and an input drops the breaks. */}
                    <textarea
                      className="field__control"
                      aria-label={`Value${of}`}
                      placeholder="Value"
                      autoComplete="off"
                      spellCheck={false}
                      rows={Math.min(variable.value.split('\n').length, 8)}
                      value={variable.value}
                      onChange={({ target }) => change({ value: target.value })}
                    />
                    <Button
                      aria-label={`Remove ${called || 'the new variable'}`}
                      onClick={() => {
                        onChange(setting, '')
                        add.current?.focus()
                      }}
                    >
                      Remove
                    </Button>
                  </div>
                  {problem && (
                    <p id={problemId} className="field-error">
                      {problem}
                    </p>
                  )}
                  {conflicts[setting]}
                </EditedSetting>
              </li>
            )
          })}
        </ul>
      )}
      <Button ref={add} onClick={() => setAdded(onAdd([{ name: '', value: '' }]))}>
        Add variable
      </Button>
      <p className="field__hint">
        To add several, paste lines like NAME=value into the name of a new variable.
      </p>
    </>
  )
}

export const RemovedVariable = ({ name, onKeep }: { name: string; onKeep: () => void }) => (
  <div className="function-variable function-variable--removed">
    <s>{name}</s>
    <Button aria-label={`Keep ${name}`} onClick={onKeep}>
      Keep it
    </Button>
  </div>
)
