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

export const desktop = { width: 1440, height: 900 }

/** Every line box of each element's text lies within the viewport, so nothing is clipped. */
export async function expectTextInsideViewport(elements: Locator) {
  await expect(elements.first()).toBeVisible()
  const clipped = await elements.evaluateAll((nodes) =>
    nodes
      .filter((node) => {
        const range = document.createRange()
        range.selectNodeContents(node)
        return [...range.getClientRects()].some(
          (rect) => rect.left < -1 || rect.right > document.documentElement.clientWidth + 1,
        )
      })
      .map((node) => node.textContent ?? ''),
  )
  expect(clipped, 'Text must not extend beyond the viewport.').toEqual([])
}

/**
 * A wide table may scroll inside its own region on a phone, but each cell in `column` stays on one
 * line so rows remain scannable.
 */
export async function expectScrollableTableWithSingleLineCells(region: Locator, column = 1) {
  const result = await region.evaluate((element, index) => {
    const cells = [...element.querySelectorAll(`tbody td:nth-child(${index})`)]
    return {
      scrolls: element.scrollWidth > element.clientWidth,
      cells: cells.length,
      wrapped: cells
        .filter((cell) => {
          const range = document.createRange()
          range.selectNodeContents(cell)
          return range.getClientRects().length !== 1
        })
        .map((cell) => cell.textContent ?? ''),
    }
  }, column)
  expect(result.scrolls, 'The table must scroll within its region.').toBe(true)
  expect(result.cells).toBeGreaterThan(0)
  expect(result.wrapped, 'Cells must stay on one line.').toEqual([])
}

/** Whether a console address names a section of a resource, as `/redis/<id>/operations` does. */
export const namesSection = (url: string) => /^\/[^/]+\/[^/]+\/[^/]+$/.test(url.split('?')[0])

/** After a resize, the current section of a resource is scrolled into its row, not cut off. */
export async function expectSelectedSectionVisible(page: Page) {
  const main = page.getByRole('main')
  // A resource page links its sections; the resources that still open in tabs use section tabs.
  const current = main
    .locator(
      '[data-testid=section-links] [aria-current], [data-testid=section-tabs] [aria-selected=true]',
    )
    .filter({ visible: true })
  await expect(current).toHaveCount(1)
  await expect
    .poll(() =>
      current.evaluate((element) => {
        const bounds = element.getBoundingClientRect()
        const row = element
          .closest('[data-testid=section-links], [data-testid=section-tabs]')!
          .getBoundingClientRect()
        return bounds.left >= row.left - 1 && bounds.right <= row.right + 1
      }),
    )
    .toBe(true)
}
