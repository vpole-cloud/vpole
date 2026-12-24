// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { createTestApp } from '../test/TestApp'
import type { Requirement } from '../data/requirements'
import { GroupOptions } from './GroupOptions'

const apps = { id: 'apps', name: 'Applications' }
const billing = { id: 'billing', name: 'Billing' }
let app: ReturnType<typeof createTestApp>
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  app = createTestApp()
})
afterEach(async () => {
  await act(async () => app.root.unmount())
  app.container.remove()
})
const show = (
  groups: { id: string; name: string }[],
  selected: string,
  state: Requirement = { kind: 'ready' },
) =>
  act(async () =>
    app.root.render(
      <select value={selected} onChange={() => {}}>
        <GroupOptions groups={groups} selected={selected} state={state} />
      </select>,
    ),
  )
const select = () => app.container.querySelector('select')!

it('keeps a selected group visible as unavailable when it is no longer offered', async () => {
  await show([apps, billing], 'apps')
  expect(select().selectedOptions[0].textContent).toBe('Applications')

  await show([billing], 'apps')

  // The select does not show Billing while the form still holds Applications, so choosing Billing
  // is a change.
  expect(select().value).toBe('apps')
  expect(select().selectedOptions[0].textContent).toBe('Selected group is no longer available')
  expect(select().selectedOptions[0].disabled).toBe(true)
})

it.each<[Requirement, string]>([
  [{ kind: 'loading' }, 'Loading choices…'],
  [{ kind: 'failed', error: 'Try later.' }, 'Could not be loaded'],
  [{ kind: 'missing' }, 'None available'],
])('says why no group is offered: %o', async (state, text) => {
  await show([], '', state)
  expect(select().textContent).toBe(text)
})
