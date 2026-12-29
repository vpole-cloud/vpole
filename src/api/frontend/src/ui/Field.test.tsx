// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { Field } from './components'

let root: Root
let container: HTMLDivElement
const render = (field: ReactNode) => act(async () => root.render(field))
const mark = () => container.querySelector('.field__required')
const control = () => container.querySelector<HTMLElement>('input, select')!
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
})

it('marks a natively required control without changing its name', async () => {
  await render(
    <Field label="Name">
      <input required />
    </Field>,
  )
  expect(mark()?.getAttribute('aria-hidden')).toBe('true')
  const name = document.getElementById(control().getAttribute('aria-labelledby')!)
  expect(name?.textContent).toBe('Name')
  expect(control().hasAttribute('aria-required')).toBe(false)
})

it('announces a field that the form itself validates, without native validation', async () => {
  await render(
    <Field label="Name" required>
      <input />
      <span>Name is required.</span>
    </Field>,
  )
  expect(mark()).not.toBeNull()
  expect(control().getAttribute('aria-required')).toBe('true')
  expect(control().hasAttribute('required')).toBe(false)
})

it('leaves an optional control unmarked', async () => {
  await render(
    <Field label="Profile" required={false} hint="Uses the default when empty.">
      <select>
        <option value="">Default</option>
      </select>
    </Field>,
  )
  expect(mark()).toBeNull()
  expect(control().hasAttribute('aria-required')).toBe(false)
})

it('keeps the control, its focus and the typed text when a suffix arrives or goes away', async () => {
  const show = (suffix?: string) =>
    render(
      <Field label="Name" suffix={suffix}>
        <input />
      </Field>,
    )
  await show()
  const input = control() as HTMLInputElement
  input.focus()
  input.value = 'shop'
  for (const suffix of ['.apps.test', undefined]) {
    await show(suffix)
    expect(container.textContent).toBe(`Name${suffix ?? ''}`)
    expect(control()).toBe(input)
    expect(document.activeElement).toBe(input)
    expect(input.value).toBe('shop')
  }
})
