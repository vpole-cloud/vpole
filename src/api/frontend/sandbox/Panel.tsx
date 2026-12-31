// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, useSyncExternalStore } from 'react'
import { currentProblems, storeState, subscribeToProblems } from './browser'
import './panel.css'
import { sandboxOptions, type SandboxOption, type SandboxState } from './state'

const labels: Record<SandboxOption, string> = {
  content: 'Content',
  user: 'User',
  deployments: 'Deployments',
  requirements: 'Requirements',
  api: 'API',
}
const valueLabels: Partial<Record<string, string>> = {
  administrator: 'platform administrator',
  'owner-administrator': 'owner and platform administrator',
  newcomer: 'without a tenant',
  'retrying-long': 'retrying for long',
  'no-profile': 'no storage profile',
  'no-target': 'new applications paused',
  'no-isolation': 'network isolation not confirmed',
  'failed-check': 'cluster does not answer',
  'no-cluster': 'no cluster connected',
}
const optionNames = Object.keys(sandboxOptions) as SandboxOption[]

/** Sandbox controls, collapsed in a corner so they do not cover the console. */
export function Panel({ state, components }: { state: SandboxState; components: boolean }) {
  const [current, setCurrent] = useState(state)
  const problems = useSyncExternalStore(subscribeToProblems, currentProblems)
  const select = (option: SandboxOption, value: string) => {
    const next = { ...current, [option]: value } as SandboxState
    storeState(next)
    setCurrent(next)
    // A loaded form must be able to meet a slow or failing save, so the API mode needs no reload.
    if (option !== 'api') window.location.reload()
  }
  return (
    <details className="sandbox-panel" open={problems.length > 0 || undefined}>
      <summary>
        Sandbox{problems.length > 0 && <strong> · {problems.length} fake API problems</strong>}
      </summary>
      <form aria-label="Sandbox" onSubmit={(event) => event.preventDefault()}>
        {optionNames.map((option) => (
          <div key={option}>
            <label htmlFor={`sandbox-${option}`}>{labels[option]}</label>
            <select
              id={`sandbox-${option}`}
              value={current[option]}
              onChange={(event) => select(option, event.target.value)}
            >
              {sandboxOptions[option].map((value) => (
                <option key={value} value={value}>
                  {valueLabels[value] ?? value}
                </option>
              ))}
            </select>
          </div>
        ))}
        <p>The API mode applies to the next request; the others reload the page.</p>
        <a href={components ? '/' : '/sandbox/components'}>
          {components ? 'Open the console' : 'Shared components'}
        </a>
      </form>
      {problems.length > 0 && (
        <ul aria-label="Fake API problems">
          {problems.map((item) => (
            <li key={`${item.request} ${item.text}`}>
              <code>{item.request}</code>
              <p>{item.text}</p>
            </li>
          ))}
        </ul>
      )}
    </details>
  )
}
