// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../../types'

/** The address that S3 clients call the endpoint. It is missing until the storage was deployed once. */
export function s3Address({ endpoints }: Pick<ResourcePlacement, 'endpoints'>) {
  const endpoint = endpoints.find(({ kind }) => kind === 's3')
  return endpoint && `${endpoint.scheme}://${endpoint.host}:${endpoint.port}`
}
