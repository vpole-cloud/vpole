// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Theme } from './contracts'

const themeKey = 'pole.console.theme'

/** The theme that the user chose, else the one of the system. */
export function initialTheme(): Theme {
  let stored: string | null = null
  try {
    stored = localStorage.getItem(themeKey)
  } catch {
    /* Use the system preference when storage is disabled. */
  }
  if (stored === 'light' || stored === 'dark') return stored
  return window.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'
}

export const showTheme = (theme: Theme) => {
  document.documentElement.dataset.theme = theme
}

export function storeTheme(theme: Theme) {
  try {
    localStorage.setItem(themeKey, theme)
  } catch {
    /* The theme remains usable in memory. */
  }
}
