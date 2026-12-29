// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef } from 'react'

/**
 * Reads again at once when `value` changes. A value in the key of the query would do it too, but then a failed
 * read would leave the new key without the data that the page already shows.
 */
export function useRefreshOn(value: string | number, refreshAfterWrite: () => Promise<unknown>) {
  const known = useRef(value)
  useEffect(() => {
    if (known.current === value) return
    known.current = value
    void refreshAfterWrite()
  }, [value, refreshAfterWrite])
}
