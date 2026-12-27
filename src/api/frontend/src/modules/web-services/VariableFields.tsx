// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, type ReactNode } from 'react'
import { Button } from '../../ui/components'
import { EditedSetting } from '../../ui/Settings'
import {
  addVariables,
  changeVariable,
  pastedVariables,
  variableRows,
  type ConfigurationDraft,
} from './configurationDraft'
import type { WebService } from './types'

/** The variables with their own values. Those of connections and secrets are changed on Connections. */
export function VariableFields({
  service,
  draft,
  problems,
  conflicts,
  onChange,
}: {
  service: WebService
  draft: ConfigurationDraft
  problems: Record<string, string>
  /** The question about a row that somebody else changed too, by the ID of the row. */
  conflicts: Record<string, ReactNode>
  onChange: (change: (draft: ConfigurationDraft) => ConfigurationDraft) => void
}) {
  const rows = variableRows(service, draft)
  const added = useRef<string | null>(null)
  const list = useRef<HTMLUListElement>(null)
  useEffect(() => {
    // The reader who added a row wants to type its name.
    if (!added.current) return
    const name = list.current?.querySelector<HTMLInputElement>(
      `[data-row="${CSS.escape(added.current)}"] input`,
    )
    // This can be the effect of an earlier render, which does not have the row yet.
    if (!name) return
    name.focus()
    added.current = null
  })
  const add = (variables: { name: string; value: string }[]) =>
    variables.map((variable) => ({ ...variable, id: `new:${crypto.randomUUID()}` }))
  return (
    <>
      <ul className="variable-list" ref={list}>
        {rows.map((row) => {
          const called = row.saved?.name ?? row.name.trim()
          const of = called ? ` of ${called}` : ' of the new variable'
          const problem = problems[row.id]
          const problemId = `problem-${row.id}`
          return (
            <li key={row.id} data-row={row.id}>
              <EditedSetting changed={row.changed}>
                {row.removed ? (
                  <div className="variable-row variable-row--removed">
                    <s>{row.saved?.name}</s>
                    <Button
                      onClick={() =>
                        onChange((current) =>
                          changeVariable(service, current, row.id, { removed: false }),
                        )
                      }
                    >
                      Keep it
                    </Button>
                  </div>
                ) : (
                  <div className="variable-row">
                    <input
                      className="field__control"
                      aria-label={`Name${of}`}
                      placeholder="Name"
                      aria-invalid={Boolean(problem)}
                      aria-describedby={problem ? problemId : undefined}
                      autoComplete="off"
                      spellCheck={false}
                      value={row.name}
                      onChange={(event) =>
                        onChange((current) =>
                          changeVariable(service, current, row.id, { name: event.target.value }),
                        )
                      }
                      onPaste={(event) => {
                        // Lines like NAME=value become rows, but only where nothing is typed yet.
                        if (row.name || row.value) return
                        const pasted = pastedVariables(event.clipboardData.getData('text'))
                        if (!pasted) return
                        event.preventDefault()
                        const next = add(pasted)
                        added.current = next.at(-1)!.id
                        onChange((current) =>
                          addVariables(
                            changeVariable(service, current, row.id, { removed: true }),
                            next,
                          ),
                        )
                      }}
                    />
                    {/* Not an input: a value can have several lines, and an input drops the breaks. */}
                    <textarea
                      className="field__control"
                      aria-label={`Value${of}`}
                      placeholder="Value"
                      autoComplete="off"
                      spellCheck={false}
                      rows={Math.min(row.value.split('\n').length, 8)}
                      value={row.value}
                      onChange={(event) =>
                        onChange((current) =>
                          changeVariable(service, current, row.id, { value: event.target.value }),
                        )
                      }
                    />
                    <Button
                      aria-label={`Remove ${called || 'the new variable'}`}
                      onClick={() =>
                        onChange((current) =>
                          changeVariable(service, current, row.id, { removed: true }),
                        )
                      }
                    >
                      Remove
                    </Button>
                  </div>
                )}
                {problem && (
                  <p id={problemId} className="field-error">
                    {problem}
                  </p>
                )}
                {conflicts[row.id]}
              </EditedSetting>
            </li>
          )
        })}
      </ul>
      <Button
        onClick={() => {
          const next = add([{ name: '', value: '' }])
          added.current = next[0].id
          onChange((current) => addVariables(current, next))
        }}
      >
        Add variable
      </Button>
      <p className="field__hint">
        To add several, paste lines like NAME=value into the name of a new variable.
      </p>
    </>
  )
}
