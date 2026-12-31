// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'

const code = (error: unknown) => (error instanceof ApiError ? error.code : '')
export const isDomainInUse = (error: unknown) =>
  code(error) === 'deployment-targets.public-base-domain-referenced'

/** Why the server refused a change of the cluster. The server's texts never contain a credential. */
export function refusalText(error: unknown): string {
  if (!error) return ''
  if (!(error instanceof ApiError)) return error instanceof Error ? error.message : String(error)
  const details = Object.values(error.fieldErrors).flat().join(' ')
  switch (error.code) {
    case 'deployment-targets.revision-conflict':
      return 'Somebody changed the cluster meanwhile. Check the values and try again.'
    case 'deployment-targets.cluster-already-connected':
      return 'A cluster is already connected. vPole manages only one.'
    case 'deployment-targets.not-found':
      return 'The cluster is no longer connected.'
    case 'deployment-targets.deletion-pending':
      return 'The cluster is being removed, so it cannot change.'
    case 'deployment-targets.connection-rejected':
      return `vPole cannot use this connection. ${details}`.trim()
    default:
      return details || error.message
  }
}
