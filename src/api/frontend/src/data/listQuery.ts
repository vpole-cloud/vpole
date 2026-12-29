// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

function positiveParam(params: URLSearchParams, key: string, fallback: number, maximum: number) {
  const value = Number(params.get(key))
  return Number.isSafeInteger(value) && value > 0 && value <= maximum ? value : fallback
}

/** The page number, page size and search text of a list, from the query of its address. */
export function readListQuery(search: string, defaultPageSize = 8) {
  const params = new URLSearchParams(search)
  return {
    pageNumber: positiveParam(params, 'page', 1, 1_000_000),
    pageSize: positiveParam(params, 'pageSize', defaultPageSize, 100),
    search: params.get('search') ?? '',
  }
}
