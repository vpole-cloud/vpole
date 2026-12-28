// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { SeaweedFSSpec } from './types'

/** The list, as breadcrumbs and links name it. */
export const seaweedFSList = 'SeaweedFS instances'
export const seaweedFSSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'buckets', label: 'Buckets', items: true },
  { id: 'credentials', label: 'Credentials' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
] as const
/** Takes the place of a bucket in the address of the form that creates one. */
export const newBucket = 'new'

export const modeLabels: Record<SeaweedFSSpec['mode'], string> = {
  SingleNode: 'Single node',
  Replicated: 'Replicated',
}
/** The disks for files. A replicated instance has three of them. */
export const diskText = ({ mode, storage }: SeaweedFSSpec) =>
  mode === 'Replicated' ? `3 × ${storage.sizeGb} GiB` : `${storage.sizeGb} GiB`
