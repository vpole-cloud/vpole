// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, type CSSProperties } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { ConfirmationDialog } from './components'

// jsdom has no layout: the test says whether the section is shown, and reports it as the browser does.
let sectionShown = true
let observed: Element[] = []
let report = () => {}
let container: HTMLElement
let root: Root
const onCancel = vi.fn()

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  sectionShown = true
  observed = []
  onCancel.mockReset()
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = false
      },
    },
  })
  Object.defineProperty(Element.prototype, 'checkVisibility', {
    configurable: true,
    value: () => sectionShown,
  })
  vi.stubGlobal(
    'ResizeObserver',
    class {
      constructor(callback: () => void) {
        report = callback
      }
      observe(element: Element) {
        observed.push(element)
      }
      disconnect() {
        report = () => {}
      }
    },
  )
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.unstubAllGlobals()
  Reflect.deleteProperty(Element.prototype, 'checkVisibility')
})

const show = ({
  busy = false,
  failure,
  around,
}: { busy?: boolean; failure?: string; around?: CSSProperties } = {}) =>
  act(async () =>
    root.render(
      <main id="app-content" tabIndex={-1}>
        <a href="/activity">Activity</a>
        <section>
          <div style={around}>
            <ConfirmationDialog
              title="Discard?"
              confirmLabel="Discard"
              busy={busy}
              failure={failure}
              onCancel={onCancel}
              onConfirm={() => {}}
            >
              Everything
            </ConfirmationDialog>
          </div>
        </section>
      </main>,
    ),
  )
const resize = (shown: boolean) =>
  act(async () => {
    sectionShown = shown
    report()
  })
const dialog = () => container.querySelector('dialog')!

it('cancels an idle question once when its section is hidden', async () => {
  await show()
  await resize(true)
  expect(dialog().open).toBe(true)
  expect(onCancel).not.toHaveBeenCalled()

  await resize(false)
  await resize(false)
  expect(dialog().open).toBe(false)
  expect(onCancel).toHaveBeenCalledTimes(1)
  expect(document.activeElement?.id).toBe('app-content')
})

it('keeps the question of a running request and shows it again with a refusal that came meanwhile', async () => {
  await show({ busy: true })
  await resize(false)
  expect(dialog().open).toBe(false)

  await show({ failure: 'Somebody was faster.' })
  await resize(false)
  expect(dialog().open).toBe(false)
  expect(onCancel).not.toHaveBeenCalled()

  await resize(true)
  expect(dialog().open).toBe(true)
  expect(dialog().textContent).toContain('Somebody was faster.')
  expect(document.activeElement?.textContent).toBe('Cancel')
})

it('does not open a question in a section that is hidden already', async () => {
  sectionShown = false
  await show()
  expect(dialog().open).toBe(false)
  expect(onCancel).toHaveBeenCalledTimes(1)
})

it('watches an element that has a box', async () => {
  await show({ around: { display: 'contents' } })
  expect(observed).toEqual([container.querySelector('section')])
})

it('takes no focus from a reader who works somewhere else when it ends', async () => {
  const before = document.createElement('button')
  document.body.prepend(before)
  before.focus()
  await show({ busy: true })
  await resize(false)
  const link = container.querySelector('a')!
  link.focus()

  await act(async () => root.render(<a href="/activity">Activity</a>))
  expect(document.activeElement).not.toBe(before)
  before.remove()
})
