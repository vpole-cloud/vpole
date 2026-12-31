// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it } from 'vitest'
import type { LostConnections, ResourceDeletionConnections } from '../data/resourceDeletion'
import { DeletionConnectionsState, LostConnectionsNotice } from './DeletionConnections'

const uploads = {
  id: 'connection-1',
  name: 'uploads',
  source: { resourceType: 'pole/web-service', resourceId: 'web-1', name: 'checkout' },
  destination: { resourceType: 'pole/seaweedfs', resourceId: 'files-1', name: null },
}
const words = (markup: string) => markup.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ')

it.each<[LostConnections, string]>([
  [
    { visible: [], hiddenCount: 1 },
    'It is restored without 1 connection in groups you cannot see, because the endpoint that it used does not exist any more.',
  ],
  [
    { visible: [], hiddenCount: 2 },
    'It is restored without 2 connections in groups you cannot see, because the endpoint that they used does not exist any more.',
  ],
  // A resource that is not registered any more has only its ID.
  [{ visible: [uploads], hiddenCount: 0 }, 'uploads · checkout → files-1 Hide'],
  [{ visible: [uploads], hiddenCount: 2 }, 'and 2 connections in groups you cannot see. Hide'],
])('names what a restore could not bring back: %j', (lost, text) => {
  expect(
    words(renderToStaticMarkup(<LostConnectionsNotice lost={lost} onHide={() => {}} />)),
  ).toContain(text)
})

it.each<[Omit<ResourceDeletionConnections, 'confirmation'>, boolean, string]>([
  [{ visible: [], hiddenCount: 0 }, true, 'It has no connections.'],
  [
    { visible: [], hiddenCount: 1 },
    true,
    'This also closes 1 connection in groups you cannot see. A restore opens it again.',
  ],
  [
    { visible: [], hiddenCount: 1 },
    false,
    'This also removes 1 connection in groups you cannot see.',
  ],
  [{ visible: [uploads], hiddenCount: 0 }, false, 'This also removes these connections: uploads'],
])('says what a deletion does to %j when a restore is possible: %s', (listed, restorable, text) => {
  const connections = {
    status: 'success' as const,
    resource: { ...listed, confirmation: 'reviewed' },
    error: '',
    refresh: () => Promise.resolve(null),
  }
  const shown = words(
    renderToStaticMarkup(
      <DeletionConnectionsState connections={connections} restorable={restorable} />,
    ),
  )
  expect(shown).toContain(text)
  expect(shown.includes('A restore opens')).toBe(restorable && listed.hiddenCount > 0)
})
