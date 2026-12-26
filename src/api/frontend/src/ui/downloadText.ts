// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** Saves text that the page has already as a file. */
export function downloadText(fileName: string, text: string) {
  const address = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }))
  const link = document.createElement('a')
  link.href = address
  link.download = fileName
  link.click()
  // The browser reads the address after the click.
  window.setTimeout(() => URL.revokeObjectURL(address), 10000)
}

/** A name that every file system takes. */
export const logFileName = (...parts: string[]) =>
  `${[...parts, new Date().toISOString().slice(0, 19)].join('-').replace(/[^\w.-]+/g, '-')}.log`
