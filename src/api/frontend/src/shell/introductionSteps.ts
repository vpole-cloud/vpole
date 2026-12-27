// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { createContext, useCallback, useContext, useMemo, useState } from 'react'
import { guideViewId } from './articles'

/**
 * The parts of the shell that the introduction points at. The identifier belongs to the element, so a
 * new look or a new word does not change it.
 */
export type ShellPart = 'menu' | 'tenant-menu' | 'navigation' | 'search' | `view-${string}`
export const shellPart = (part: ShellPart) => ({ 'data-shell-part': part })
/** The menu exists twice while the drawer of a narrow screen is open, so there can be two elements. */
export const findShellParts = (part: ShellPart) =>
  document.querySelectorAll<HTMLElement>(`[data-shell-part="${part}"]`)

export interface IntroductionStep {
  part: ShellPart
  /** The element is in the menu, which a narrow screen shows only for such a step. */
  inMenu?: boolean
  title: string
  text: string
  /** Said only where a keyboard is likely. */
  shortcut?: string
}

/** The sentences are those of the articles in the Guide. */
export const introductionSteps: readonly IntroductionStep[] = [
  {
    part: 'tenant-menu',
    inMenu: true,
    title: 'Tenant',
    text: 'A workspace with its own members, groups and resources. If you belong to several tenants, switch between them here.',
  },
  {
    part: 'navigation',
    inMenu: true,
    title: 'Menu',
    text: 'The menu lists resources by type, from all the groups that you have access to.',
  },
  {
    part: 'view-resource-groups',
    inMenu: true,
    title: 'Resource groups',
    text: 'A resource group keeps the parts of one application together. Every resource belongs to one group.',
  },
  {
    part: 'search',
    title: 'Search',
    text: 'Finds resources, pages and articles.',
    shortcut: 'Press ⌘/Ctrl K on any page.',
  },
  {
    part: `view-${guideViewId}`,
    title: 'Guide',
    text: 'Articles that explain how vPole works. You can start this introduction again from there.',
  },
]

const answerKey = (userId: string) => `pole.introduction.${userId}`
const hasAnswered = (userId: string) => {
  try {
    return localStorage.getItem(answerKey(userId)) !== null
  } catch {
    return false
  }
}
const storeAnswer = (userId: string) => {
  try {
    localStorage.setItem(answerKey(userId), 'answered')
  } catch {
    /* Without storage the answer lasts as long as the page. */
  }
}

export interface IntroductionStart {
  /** The user has neither finished the introduction nor refused it in this browser. */
  offered: boolean
  start: () => void
  refuse: () => void
}
/** Null without a tenant: the introduction explains the menu of a tenant. */
export const IntroductionContext = createContext<IntroductionStart | null>(null)
export const useIntroductionStart = () => useContext(IntroductionContext)

/**
 * The introduction in the shell. It belongs to the `place` where it started, so it closes when the
 * page or the tenant changes.
 */
export function useIntroduction(userId: string, place: string) {
  const [answeredBy, setAnsweredBy] = useState<string>()
  const [shown, setShown] = useState<{
    place: string
    steps: readonly IntroductionStep[]
    index: number
  } | null>(null)
  if (shown && shown.place !== place) setShown(null)
  const answer = useCallback(() => {
    storeAnswer(userId)
    setAnsweredBy(userId)
  }, [userId])
  const offered = answeredBy !== userId && !hasAnswered(userId)
  const start = useMemo<IntroductionStart>(
    () => ({
      offered,
      start: () => {
        const steps = introductionSteps.filter(({ part }) => findShellParts(part).length > 0)
        if (steps.length) setShown({ place, steps, index: 0 })
      },
      refuse: () => {
        answer()
        // The offer disappears with the button that has the focus.
        document.getElementById('app-content')?.focus({ preventScroll: true })
      },
    }),
    [offered, place, answer],
  )
  return {
    start,
    shown,
    move: (index: number) => setShown((current) => current && { ...current, index }),
    close: () => setShown(null),
    finish: () => {
      answer()
      setShown(null)
    },
  }
}
