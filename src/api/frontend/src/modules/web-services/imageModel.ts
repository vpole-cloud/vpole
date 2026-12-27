// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ChangeRelease } from './changeTypes'
import type { WebServiceSpec } from './types'

/** The exact image of a release where vPole knows its digest. */
export const imageAddress = ({ server, name, tag, digest }: NonNullable<ChangeRelease['image']>) =>
  digest ? `${server}/${name}@${digest}` : `${server}/${name}:${tag}`

export function imageDescription(spec: WebServiceSpec): string {
  if (!spec.image)
    return spec.imageAuthority?.mode === 'UnboundSourceBuild'
      ? 'Awaiting build configuration'
      : 'Awaiting first artifact'
  const repository = `${spec.image.server}/${spec.image.name}`
  return spec.imageAuthority?.digest
    ? `${repository}@${spec.imageAuthority.digest}`
    : `${repository}:${spec.image.tag}`
}
