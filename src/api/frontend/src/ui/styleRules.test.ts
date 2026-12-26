// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { globSync, readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'

const root = resolve(import.meta.dirname, '../..')
const read = (path: string) =>
  readFileSync(resolve(root, path), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '')
const tokenFile = 'src/ui/tokens.css'
const tokens = read(tokenFile)
const styles = globSync('{src,sandbox}/**/*.css', { cwd: root })
  .filter((path) => path !== tokenFile)
  .map((path) => ({ path, text: read(path) }))
const components = globSync('{src,sandbox}/**/*.tsx', { cwd: root })
  .filter((path) => !path.endsWith('.test.tsx'))
  .map((path) => ({ path, text: read(path) }))

/** Every declaration of the style sheets as `file: property: value`. */
const declarations = styles.flatMap(({ path, text }) =>
  [...text.matchAll(/([\w-]+)\s*:\s*([^;{}]+);/g)].map(([, property, value]) => ({
    property,
    value: value.trim(),
    where: `${path}: ${property}: ${value.trim()}`,
  })),
)
const literalColor =
  /#[\da-f]{3,8}\b|\b(?:rgb|hsl|hwb|lab|lch|oklab|oklch|color)a?\(|\b(?:white|black|red|green|blue|yellow|orange|gray|grey)\b/i
const violations = (broken: (item: (typeof declarations)[number]) => boolean) =>
  declarations.filter(broken).map((item) => item.where)

describe('Style sheets take the look from tokens.css', () => {
  it('finds the style sheets', () => {
    expect(styles.map((item) => item.path)).toContain('src/App.css')
    expect(declarations.length).toBeGreaterThan(500)
  })

  it('has no literal color', () => {
    expect(violations(({ value }) => literalColor.test(value))).toEqual([])
    // An attribute of an element or of an SVG shape.
    const inline = components.flatMap(({ path, text }) =>
      [
        ...text.matchAll(
          /\b(?:style|fill|stroke|color|background\w*)[=:]\s*(\{\{[^}]*\}\}|["'][^"']*["'])/g,
        ),
      ]
        .filter(([, value]) => literalColor.test(value))
        .map(([match]) => `${path}: ${match}`),
    )
    expect(inline).toEqual([])
  })

  it('rounds corners only with a token', () => {
    expect(
      violations(
        ({ property, value }) =>
          /^border.*radius$/.test(property) &&
          !value.split(/\s+/).every((part) => part === '0' || /^var\(--corner[\w-]*\)$/.test(part)),
      ),
    ).toEqual([])
  })

  it('sets fonts and their sizes only with a token', () => {
    expect(
      violations(
        ({ property, value }) =>
          (property === 'font' && value !== 'inherit') ||
          (property === 'font-family' && !/^(inherit|var\(--font-[\w-]+\))$/.test(value)) ||
          (property === 'font-size' &&
            !/^(inherit|100%|var\(--text-[\w-]+\)( !important)?)$/.test(value)),
      ),
    ).toEqual([])
  })

  it('uses every token and only defined ones', () => {
    const defined = new Set([...tokens.matchAll(/(--[\w-]+)\s*:/g)].map(([, name]) => name))
    const used = new Set(
      [...styles, ...components].flatMap(({ text }) =>
        [...text.matchAll(/var\((--[\w-]+)/g)].map(([, name]) => name),
      ),
    )
    expect([...used].filter((name) => !defined.has(name))).toEqual([])
    expect([...defined].filter((name) => !used.has(name))).toEqual([])
  })
})

/** The colors of a theme; the dark one changes only some of them. */
const colorsOf = (theme: 'light' | 'dark') => {
  const [light, dark] = tokens.split(":root[data-theme='dark']")
  const from = (text: string) =>
    [...text.matchAll(/--color-([\w-]+):\s*(#[\da-f]{6});/g)].map(([, name, value]) => [
      name,
      value,
    ])
  return Object.fromEntries([...from(light), ...(theme === 'dark' ? from(dark) : [])])
}
const luminance = (color: string) => {
  const [r, g, b] = [1, 3, 5].map((start) => {
    const channel = parseInt(color.slice(start, start + 2), 16) / 255
    return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}
const contrast = (one: string, other: string) => {
  const [light, dark] = [luminance(one), luminance(other)].sort((a, b) => b - a)
  return (light + 0.05) / (dark + 0.05)
}

/** The colors that appear on each background: text needs 4.5:1, the edge of a control 3:1. */
const onBackground: [background: string, text: string[], edges: string[]][] = [
  ...['page', 'surface'].map((background): [string, string[], string[]] => [
    background,
    ['text', 'text-soft', 'link', 'ready', 'updating', 'attention'],
    ['control', 'focus', 'action'],
  ]),
  ['selected', ['text', 'text-soft', 'link', 'ready', 'updating', 'attention'], ['focus']],
  ['attention-surface', ['text', 'attention', 'link'], ['focus']],
  ['action', ['on-action'], []],
  ['log', ['log-text', 'log-soft'], []],
  ...['ready', 'updating', 'updating-stripe', 'attention', 'plain'].map(
    (state): [string, string[], string[]] => [`tile-${state}`, ['tile-text'], []],
  ),
  ['sidebar', ['sidebar-text', 'sidebar-text-strong'], ['sun', 'field']],
  ['scene', ['sidebar-text-strong'], ['sun', 'field']],
  ['sidebar-selected', ['sidebar-text', 'sidebar-text-strong'], ['sun']],
]

describe.each(['light', 'dark'] as const)('Contrast in the %s theme', (theme) => {
  const colors = colorsOf(theme)
  it.each(onBackground)('is enough on %s', (background, text, edges) => {
    const weak = [
      ...text.map((name) => [name, 4.5] as const),
      ...edges.map((name) => [name, 3] as const),
    ]
      .map(([name, required]) => ({
        name,
        required,
        ratio: contrast(colors[name], colors[background]),
      }))
      .filter(({ ratio, required }) => !(ratio >= required))
    expect(weak).toEqual([])
  })
})
