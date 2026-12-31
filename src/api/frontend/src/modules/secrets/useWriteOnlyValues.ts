// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useLayoutEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'

export interface ValueRow {
  key: string
  value: string
  confirmed?: boolean
  /** Whether the value is readable. A row starts hidden, and forgetting its value hides it again. */
  shown?: boolean
}
/** Why entered values were forgotten: the form was left, or the window was without the focus for too long. */
export type ClearReason = 'left' | 'away'

/**
 * A text as it is saved. One line that ends with a break is what a terminal copies, and the break is no part of
 * it. A text with several lines, such as a certificate, stays as it is.
 */
export const savedValue = (value: string) => value.replace(/^([^\n]*)\n+$/, '$1')
export const savedValues = (rows: readonly ValueRow[]) =>
  Object.fromEntries(rows.map(({ key, value }) => [key, savedValue(value)]))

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

const isFilled = (row: ValueRow) => Boolean(row.value || row.confirmed)
const emptyRows = (keys: readonly string[]): ValueRow[] =>
  keys.length ? keys.map((key) => ({ key, value: '' })) : [{ key: '', value: '' }]

export function useWriteOnlyValues(keys: readonly string[] = []) {
  const [{ rows, cleared }, setState] = useState<{ rows: ValueRow[]; cleared: ClearReason | null }>(
    () => ({ rows: emptyRows(keys), cleared: null }),
  )
  const setRows = useCallback((rows: ValueRow[]) => setState((state) => ({ ...state, rows })), [])
  /** Forgets and hides the values, keeps the key names and remembers why values were lost. */
  const clear = useCallback(
    (reason: ClearReason) =>
      setState((state) =>
        state.rows.some((row) => isFilled(row) || row.shown)
          ? {
              rows: state.rows.map(({ key }) => ({ key, value: '' })),
              cleared: state.rows.some(isFilled) ? reason : state.cleared,
            }
          : state,
      ),
    [],
  )
  /** Starts again with other keys, for example after the values were accepted. */
  const restart = useCallback(
    (keys: readonly string[]) => setState({ rows: emptyRows(keys), cleared: null }),
    [],
  )
  /** Takes other keys and keeps what is still entered, and why the rest was cleared. */
  const replaceKeys = useCallback(
    (keys: readonly string[]) =>
      setState((state) => ({
        ...state,
        rows: emptyRows(keys).map((row) => state.rows.find(({ key }) => key === row.key) ?? row),
      })),
    [],
  )
  return { rows, setRows, filled: rows.some(isFilled), cleared, clear, restart, replaceKeys }
}

/** How long entered values stay while the window does not have the focus. */
const awayLimit = 5 * 60_000

/**
 * The one rule for when entered values are forgotten: at once when the form is no longer shown, and
 * after five minutes when the window loses the focus, so that values can be copied from another one.
 * The returned check belongs right before the values are used: it forgets values that are too old, and
 * says whether they may still be used.
 */
export function useClearOnLeave(
  forget: (reason: ClearReason) => void,
  filled: boolean,
  active = true,
) {
  // Outlives a new `forget`, for example after a change of permissions while the person is away.
  const away = useRef<{ since: number; checked: number } | null>(null)
  // A browser slows down or stops timers, so only the clock says how much time has passed. The update is
  // synchronous, so that old values are gone before the next paint and before a click arrives.
  const check = useCallback(() => {
    const now = Date.now()
    const { since, checked } = away.current ?? { since: now, checked: now }
    // A clock that was set back since the last check no longer tells how much time has passed.
    const inTime = now >= checked && now - since < awayLimit
    if (!inTime) flushSync(() => forget('away'))
    if (!document.hidden && document.hasFocus()) away.current = null
    else if (away.current) away.current.checked = now
    return inTime
  }, [forget])
  // Before the next paint, so that no other section is ever shown with the values still in the page.
  useLayoutEffect(() => {
    if (!active) {
      away.current = null
      forget('left')
      return
    }
    let timer: number | undefined
    const watch = () => {
      window.clearInterval(timer)
      if (filled && away.current) timer = window.setInterval(update, 1000)
    }
    const update = () => {
      check()
      if (!away.current) window.clearInterval(timer)
    }
    const leave = () => {
      const now = Date.now()
      away.current ??= { since: now, checked: now }
      watch()
    }
    const comeBack = () => {
      check()
      away.current = null
      window.clearInterval(timer)
    }
    const visibility = () => (document.hidden ? leave() : update())
    // The browser can keep a page that it left and show it again with "Back".
    const leavePage = () => flushSync(() => forget('left'))
    watch()
    window.addEventListener('blur', leave)
    window.addEventListener('focus', comeBack)
    window.addEventListener('pagehide', leavePage)
    document.addEventListener('visibilitychange', visibility)
    return () => {
      window.clearInterval(timer)
      window.removeEventListener('blur', leave)
      window.removeEventListener('focus', comeBack)
      window.removeEventListener('pagehide', leavePage)
      document.removeEventListener('visibilitychange', visibility)
    }
  }, [forget, check, filled, active])
  return check
}
