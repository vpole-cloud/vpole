// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'

/** The page of a list. It lives in the address, so Reload and Back return to it. */
export function usePageNumber(): [page: number, open: (page: number) => void] {
  const { navigation } = useAppServices()
  const value = Number(new URLSearchParams(navigation.search).get('page'))
  return [
    Number.isSafeInteger(value) && value > 1 ? value : 1,
    (page) => navigation.setSearch(new URLSearchParams(page > 1 ? { page: String(page) } : {})),
  ]
}
