// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../../types'
import { deploymentStatus } from '../operations/deploymentStatus'

/**
 * Whether the S3 address of a deleted instance still closes. The server reports this wait as a failed attempt, and an
 * attempt that runs has no code. #500 gives such a wait a state of its own, and then only the first line stays here.
 */
export function isClosing(placement: ResourcePlacement) {
  const { kind, label } = deploymentStatus(placement)
  return (
    // It is "Creating" when the instance was deleted before its first deployment ended.
    ['Creating', 'Updating'].includes(label) ||
    (kind === 'retrying' &&
      placement.desiredOperation === 'Apply' &&
      (placement.failureCode ?? 'SeaweedFSAccessClosing') === 'SeaweedFSAccessClosing')
  )
}
