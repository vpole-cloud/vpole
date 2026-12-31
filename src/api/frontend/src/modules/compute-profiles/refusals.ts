// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'

/** Why the server refused to store a profile, for a refusal that belongs to no single field. */
export function refusalText(error: unknown): string {
  if (!error) return ''
  if (!(error instanceof ApiError)) return error instanceof Error ? error.message : String(error)
  const details = Object.values(error.fieldErrors).flat().join(' ')
  switch (error.code) {
    case 'compute-profiles.revision-conflict':
      return 'Somebody changed this profile meanwhile. Check the values and save again.'
    case 'compute-profiles.default-demotion-forbidden':
      return 'This is the default profile. Make another profile the default first.'
    case 'compute-profiles.target-mappings.invalid':
      return `The cluster cannot offer this profile. ${details}`.trim()
    case 'compute-profiles.tenant-access.tenants-not-found':
      return 'One of the selected tenants no longer exists. The API can change the selection.'
    case 'compute-profiles.technical-name-conflict':
      // The field says it.
      return ''
    default:
      return details || error.message
  }
}

export const isNameTaken = (error: unknown) =>
  error instanceof ApiError && error.code === 'compute-profiles.technical-name-conflict'
export const isInUse = (error: unknown) =>
  error instanceof ApiError && error.code === 'resource-deployments.compute-profile-referenced'
