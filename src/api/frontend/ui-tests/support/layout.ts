// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, type Locator, type Page } from '@playwright/test'

export const mobile = { width: 390, height: 844 }

/** The page must not scroll sideways; layout assertions that survive a redesign. */
export async function expectFitsViewport(page: Page) {
  await expect
    .poll(() => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), {
      message: 'The page must fit the viewport width.',
    })
    .toBe(true)
}

/** Opens the console in a colour theme, as a returning user who chose it would. */
export async function useTheme(page: Page, theme: 'light' | 'dark') {
  await page.addInitScript((value) => localStorage.setItem('pole.console.theme', value), theme)
}

/**
 * Every visible text element inside `root` must reach the WCAG AA contrast ratio (4.5:1) against the
 * background it is painted on. This holds in either theme and through a redesign, unlike screenshots.
 */
export async function expectReadableText(root: Locator) {
  const failures = await root.evaluate((element) => {
    const parse = (value: string) => {
      const [r = 0, g = 0, b = 0, a = 1] = (value.match(/[\d.]+/g) ?? []).map(Number)
      return { r, g, b, a: value.startsWith('rgba') || value.includes('/') ? a : 1 }
    }
    const luminance = ({ r, g, b }: { r: number; g: number; b: number }) => {
      const [lr, lg, lb] = [r, g, b].map((channel) => {
        const c = channel / 255
        return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
      })
      return 0.2126 * lr + 0.7152 * lg + 0.0722 * lb
    }
    const background = (node: Element | null): { r: number; g: number; b: number } => {
      for (let current = node; current; current = current.parentElement) {
        const color = parse(getComputedStyle(current).backgroundColor)
        if (color.a >= 1) return color
      }
      return { r: 255, g: 255, b: 255 }
    }
    const blend = (top: ReturnType<typeof parse>, under: { r: number; g: number; b: number }) => ({
      r: top.r * top.a + under.r * (1 - top.a),
      g: top.g * top.a + under.g * (1 - top.a),
      b: top.b * top.a + under.b * (1 - top.a),
    })
    const problems: string[] = []
    for (const node of [element, ...element.querySelectorAll('*')]) {
      const ownText = [...node.childNodes].some(
        (child) => child.nodeType === Node.TEXT_NODE && child.textContent?.trim(),
      )
      const box = node.getBoundingClientRect()
      const style = getComputedStyle(node)
      if (!ownText || !box.width || !box.height || style.visibility === 'hidden') continue
      if ((node as HTMLButtonElement).disabled) continue // WCAG exempts inactive controls.
      const under = background(node)
      const text = blend(parse(style.color), under)
      const [light, dark] = [luminance(text), luminance(under)].sort((a, b) => b - a)
      const ratio = (light + 0.05) / (dark + 0.05)
      if (ratio < 4.5)
        problems.push(
          `"${node.textContent?.trim().slice(0, 40)}" has contrast ${ratio.toFixed(2)}:1`,
        )
    }
    return problems
  })
  expect(failures, 'Text must reach a 4.5:1 contrast ratio against its background.').toEqual([])
}
