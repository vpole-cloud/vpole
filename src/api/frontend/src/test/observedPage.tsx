// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { act, useLayoutEffect, type ComponentType } from 'react'
import { useQuerySession, type QuerySession } from '../data/querySession'

let session: QuerySession

/** The page itself instead of its lazy import, reporting the query session it renders in. */
export function observed<Props extends object>(Page: ComponentType<Props>) {
  return function ObservedPage(props: Props) {
    const current = useQuerySession()
    useLayoutEffect(() => {
      session = current
    }, [current])
    return <Page {...props} />
  }
}

/** Reads everything on the page again, as polling and realtime do, without waiting for the answers. */
export const startReread = () =>
  act(async () => {
    void session.client.refetchQueries({ type: 'active' })
  })

/** Reads everything on the page again and waits for the answers. */
export const reread = () =>
  act(async () => {
    await session.client.refetchQueries({ type: 'active' })
  })
