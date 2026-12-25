// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useLayoutEffect, useState } from 'react'

export interface ValueRow {
  key: string
  value: string
  confirmed?: boolean
}
export function validateValues(rows: ValueRow[]): string {
  if (rows.some((row) => !row.confirmed))
    return 'Enter every value or explicitly choose an empty value.'
  if (
    !rows.length ||
    rows.length > 64 ||
    rows.some((row) => !/^[A-Za-z0-9_.-]{1,128}$/.test(row.key))
  )
    return 'Use 1–64 keys containing letters, digits, underscores, periods or hyphens (up to 128 characters).'
  if (new Set(rows.map((row) => row.key)).size !== rows.length) return 'Each key must be unique.'
  if (rows.reduce((size, row) => size + new TextEncoder().encode(row.value).length, 0) > 65536)
    return 'The complete values must fit within 64 KiB.'
  return ''
}

const emptyRows = (keys: readonly string[]): ValueRow[] =>
  keys.length ? keys.map((key) => ({ key, value: '' })) : [{ key: '', value: '' }]

export function useWriteOnlyValues(keys: readonly string[] = []) {
  const [{ rows, cleared }, setState] = useState(() => ({ rows: emptyRows(keys), cleared: false }))
  const setRows = useCallback((rows: ValueRow[]) => setState((state) => ({ ...state, rows })), [])
  /** Forgets the values, keeps the key names and remembers that something was lost. */
  const clear = useCallback(
    () =>
      setState((state) =>
        state.rows.some((row) => row.value || row.confirmed)
          ? { rows: state.rows.map(({ key }) => ({ key, value: '' })), cleared: true }
          : state,
      ),
    [],
  )
  /** Starts again with other keys, for example after the values were accepted. */
  const restart = useCallback(
    (keys: readonly string[]) => setState({ rows: emptyRows(keys), cleared: false }),
    [],
  )
  /** Takes other keys and keeps the values that are still entered, so cleared values stay cleared. */
  const replaceKeys = useCallback(
    (keys: readonly string[]) =>
      setState((state) => ({
        ...state,
        rows: keys.map((key) => state.rows.find((row) => row.key === key) ?? { key, value: '' }),
      })),
    [],
  )
  return { rows, setRows, cleared, clear, restart, replaceKeys }
}

/**
 * The one rule for when entered values are forgotten: the form is no longer shown, another tab or
 * window is used, or the window loses the focus.
 */
export function useClearOnLeave(clear: () => void, cancel: () => void, active = true) {
  // Before the next paint, so that no other section is ever shown with the values still in the page.
  useLayoutEffect(() => {
    const hide = () => {
      clear()
      cancel()
    }
    if (!active) {
      hide()
      return
    }
    const visibility = () => {
      if (document.hidden) hide()
    }
    window.addEventListener('blur', hide)
    document.addEventListener('visibilitychange', visibility)
    return () => {
      window.removeEventListener('blur', hide)
      document.removeEventListener('visibilitychange', visibility)
    }
  }, [clear, cancel, active])
}
