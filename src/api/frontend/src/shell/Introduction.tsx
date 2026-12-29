// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { Button } from '../ui/components'
import { useModalDialog } from '../ui/useModalDialog'
import { findShellParts, type IntroductionStep, type ShellPart } from './introductionSteps'
import './introduction.css'

/** The space around the framed element, and between the frame and the card. */
const framePadding = 4
const gap = 14
/** What stays free at the edges of the window, so that the whole frame is visible there. */
const edge = 4
const cardEdge = 12

interface Placement {
  frame: { left: number; top: number; width: number; height: number }
  /** A narrow screen has no room beside the element, so the card stays at the bottom. */
  card?: { left: number; top: number }
}

/** Scrolls a low menu until the element is in sight above `limit`. The page itself does not move. */
function reveal(menu: HTMLElement, element: HTMLElement, limit: number) {
  const box = element.getBoundingClientRect()
  if (box.top < edge) menu.scrollTop += box.top - edge
  else if (box.bottom > limit) {
    // The whole menu can be higher than the space for it; then its beginning has to be in sight.
    const fits = box.height <= limit - edge
    if (fits || box.top > limit / 2) menu.scrollTop += Math.min(box.bottom - limit, box.top - edge)
  }
}

/** Undefined until the dialog is open, and null when the element of the step is gone. */
function place(part: ShellPart, card: HTMLElement): Placement | null | undefined {
  const cardBox = card.getBoundingClientRect()
  if (!cardBox.height) return undefined
  const element = [...findShellParts(part)].find((item) => item.getClientRects().length > 0)
  if (!element) return null
  const menu = element.closest<HTMLElement>('[data-shell-part="menu"]')
  const narrow = window.matchMedia('(max-width: 640px)').matches
  // The card must not cover the element.
  const limit = narrow ? cardBox.top - 2 * edge : window.innerHeight - edge
  if (menu) reveal(menu, element, limit - framePadding)
  const box = element.getBoundingClientRect()
  const left = Math.max(edge, box.left - framePadding)
  const top = Math.max(edge, box.top - framePadding)
  const right = Math.min(window.innerWidth - edge, box.right + framePadding)
  const bottom = Math.min(limit, box.bottom + framePadding)
  const within = (value: number, size: number, available: number) =>
    Math.max(cardEdge, Math.min(value, available - size - cardEdge))
  return {
    frame: { left, top, width: Math.max(0, right - left), height: Math.max(0, bottom - top) },
    // Beside an element of the menu, below one of the top band.
    card: narrow
      ? undefined
      : {
          left: within(menu ? right + gap : box.left, cardBox.width, window.innerWidth),
          top: within(menu ? top : bottom + gap, cardBox.height, window.innerHeight),
        },
  }
}

/**
 * Follows the element of a step. Many things move it, such as the window, zoom, a late font or the menu
 * that scrolls, so its place is read in every frame while the introduction is open.
 */
function usePlacement(part: ShellPart, card: RefObject<HTMLElement | null>) {
  const [placement, setPlacement] = useState<Placement | null>()
  useLayoutEffect(() => {
    let request = 0
    const measure = () => {
      const next = place(part, card.current!)
      setPlacement((current) => (JSON.stringify(current) === JSON.stringify(next) ? current : next))
      request = requestAnimationFrame(measure)
    }
    measure()
    return () => cancelAnimationFrame(request)
  }, [part, card])
  return placement
}

/** Explains the parts of the shell one after another. It changes nothing and sends no request. */
export function Introduction({
  steps,
  index,
  onMove,
  onClose,
  onFinish,
}: {
  steps: readonly IntroductionStep[]
  index: number
  onMove: (index: number) => void
  onClose: () => void
  onFinish: () => void
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const card = useRef<HTMLDivElement>(null)
  const next = useRef<HTMLButtonElement>(null)
  const textId = useId()
  const { part, title, text, shortcut } = steps[index]
  const last = index === steps.length - 1
  useLayoutEffect(() => {
    // The steps can scroll a low menu, which then returns to where it was.
    const menus = [...findShellParts('menu')].map((menu) => ({ menu, top: menu.scrollTop }))
    return () => menus.forEach(({ menu, top }) => (menu.scrollTop = top))
  }, [])
  const placement = usePlacement(part, card)
  useModalDialog(dialog, onClose, next)
  useEffect(
    () => () => {
      // The control that started the introduction is gone, such as the offer after the last step.
      if (document.activeElement === document.body)
        document.getElementById('app-content')?.focus({ preventScroll: true })
    },
    [],
  )
  useEffect(() => {
    // The first step has no Back, which may have had the focus.
    if (!dialog.current!.contains(document.activeElement)) next.current?.focus()
  }, [index])
  return (
    <dialog
      ref={dialog}
      className={`introduction${placement ? '' : placement === null ? ' introduction--no-frame' : ' introduction--opening'}`}
      aria-label="How the console works"
      aria-describedby={textId}
      onCancel={(event) => {
        event.preventDefault()
        onClose()
      }}
    >
      {placement && <div className="introduction__frame" style={placement.frame} />}
      <div ref={card} className="introduction__card" style={placement?.card}>
        {!last && (
          <Button variant="link" className="introduction__skip" onClick={onClose}>
            Skip
          </Button>
        )}
        {/* The dialog keeps its name, so a screen reader hears each step once, from here. */}
        <div id={textId} aria-live="polite" aria-atomic="true">
          <small>
            {index + 1} of {steps.length}
          </small>
          <h2>{title}</h2>
          <p>
            {text}
            {shortcut && <span className="introduction__shortcut"> {shortcut}</span>}
          </p>
        </div>
        <div className="introduction__actions">
          {index > 0 && <Button onClick={() => onMove(index - 1)}>Back</Button>}
          <Button
            ref={next}
            variant="primary"
            onClick={() => (last ? onFinish() : onMove(index + 1))}
          >
            {last ? 'Done' : 'Next'}
          </Button>
        </div>
      </div>
    </dialog>
  )
}
